# LittleBit container (`.lbit`)

**LittleBit is lossy.** Like JPEG or MP3, it keeps an approximation, not the original. Every
qualifying weight matrix of a model checkpoint becomes binary low-rank factors with FP16 scales, at
a fraction of a bit per weight. Decoding produces a safetensors file of the same shape and dtype
whose quantised tensors hold approximated weights. Every other tensor and the header come back byte
for byte.

The method comes from Samsung Research's two papers:

- B. Lee, D. Kim, Y. You, Y. Kim, *LittleBit: Ultra Low-Bit Quantization via Latent
  Factorization*, NeurIPS 2025, [arXiv:2506.13771](https://arxiv.org/abs/2506.13771).
- B. Lee, Y. Kim, *LittleBit-2: Maximizing the Spectral Energy Gain in Sub-1-Bit LLMs via Latent
  Geometry Alignment*, ICML 2026, [arXiv:2603.00042](https://arxiv.org/abs/2603.00042).

The container is this repository's own. The papers define no file format, and the authors' code
(SamsungLabs/LittleBit, CC BY-NC 4.0) keeps PyTorch checkpoints. That code is not licence-compatible
and was not used: the implementation follows the equations in the papers.

## The representation

Each `d_out × d_in` matrix `W` is replaced by one or two paths of rank `r`:

```
Ŵ = Σ_paths diag(h) · Ub · diag(l) · Vbᵀ · diag(g)
Ub ∈ {±1}^(d_out × r),  Vb ∈ {±1}^(d_in × r),  h ∈ R^d_out,  g ∈ R^d_in,  l ∈ R^r  (FP16)
```

The second path is residual compensation (LittleBit §3.3). It is initialised on
`W − Ŵ_primary`, and the two paths are then optimised together.

Effective bits per weight follow the papers' accounting (LittleBit appendix D, LittleBit-2
appendix H.3), with `paths` = 1 or 2:

```
bpw = paths · (r·(d_out + d_in) + 16·(d_out + d_in) + 16·r) / (d_out · d_in)
```

Given a target, the rank is the largest that stays within it, and never less than 1. For example,
a 4096 × 4096 matrix with both paths has rank 546 at 0.55 bpw and rank 86 at 0.1 bpw.

## How a matrix is compressed

1. **Truncated SVD.** A seeded randomized range finder (Halko, Martinsson, Tropp 2011) with
   power iterations, followed by a one-sided Jacobi SVD of the projected matrix. Small matrices go
   straight to Jacobi. The factors are `Û = U_r·Σ_r^½` and `V̂ = V_r·Σ_r^½`.
2. **LittleBit-2 only: Joint-ITQ.** Start from a random orthogonal `R`, then alternate
   `B = sign([Û; V̂]·R)` with the orthogonal Procrustes update `R = Ψ·Φᵀ`, where
   `SVD(Bᵀ·[Û; V̂]) = Φ·Ω·Ψᵀ`. The default is 50 alternations. Afterwards `Û ← Û·R` and
   `V̂ ← V̂·R`; the product `Û·V̂ᵀ` is unchanged.
3. **Dual-SVID.** The signs of `Û` and `V̂` become `Ub` and `Vb`. Rank-1 fits `|Û| ≈ h·l_uᵀ` and
   `|V̂| ≈ g·l_vᵀ` (power iteration on the non-negative magnitudes) give `h`, `g` and
   `l = l_u ⊙ l_v`.
4. **Residual path.** Steps 1–3 run again on `W − Ŵ_primary`.
5. **Optimisation.** This stands in for the papers' quantisation-aware training, at the level of
   one layer. Adam updates the latent factors and all three scales of both paths, with the step
   decayed on a cosine schedule. The gradient goes through `sign` by the straight-through
   estimator, or by SmoothSign (`tanh(k·x)`, `k = 100` per factor RMS). With no calibration data
   the loss is `‖W − Ŵ‖²_F / ‖W‖²_F`. With calibration activations `X` it is the output error
   `‖X·Wᵀ − X·Ŵᵀ‖²_F / ‖X·Wᵀ‖²_F`, computed in the factorised form of LittleBit's proposition 1:
   layer-wise distillation with the original layer as teacher. The best state seen is kept.
6. **Freeze.** The scales are rebalanced so `h`, `g` and `l` have equal RMS (the product does not
   change), then rounded to FP16, and the signs are packed.

What is not done is the papers' whole-model QAT: knowledge distillation from the full model's
logits and hidden states over a training corpus (WikiText-2 and C4, five epochs). That needs the
model run end to end, which nothing in this repository does. The layer-wise objective in step 5 is
the substitute. Expect higher error than the papers' trained checkpoints, most of all below about
0.3 bpw.

## Which tensors are quantised

A tensor is quantised when every one of these holds:

- its dtype is `F32`, `F16`, `BF16` or `F64`;
- it is 2-D, both dimensions at least 16 (`MinDimension`) and at least 65536 elements
  (`MinElements`);
- its name contains neither `embed` nor `lm_head`. As in the papers, embeddings and the output
  head stay at full precision;
- the factors are smaller than the tensor at the chosen rank.

Everything else (norms, biases, embeddings, integer tensors, 1-D and 3-D+ tensors) is copied
verbatim.

## File layout (version 1)

All integers are little-endian.

| Offset | Size | Field |
|---|---|---|
| 0 | 4 | magic `LBIT` |
| 4 | 2 | `1A 0A` (SUB, LF: stops text-mode tools early, catches CRLF damage) |
| 6 | 1 | container version, `1` |
| 7 | 1 | flags, `0` (reserved) |
| 8 | 8 | `H`, length of the embedded safetensors JSON header |
| 16 | `H` | the original safetensors JSON header, verbatim (padding included) |
| 16+`H` | 8 | `D`, length of the original data buffer |
| … | … | segments, in data-buffer order, together covering exactly `D` bytes |
| end−4 | 4 | CRC-32 (IEEE) of every byte before it |

A **raw segment** (type `0`) carries data-buffer bytes verbatim. Consecutive tensors that are not
quantised share one raw segment.

| Size | Field |
|---|---|
| 1 | `0` |
| 8 | length `n` (> 0) |
| `n` | the bytes |

A **LittleBit segment** (type `1`) replaces exactly one tensor, which the header must place at the
current data-buffer offset. On decoding it produces that tensor's bytes in its header dtype.

| Size | Field |
|---|---|
| 1 | `1` |
| 2 | name length `k` |
| `k` | tensor name, UTF-8 |
| 1 | variant: `1` LittleBit, `2` LittleBit-2 (informational; decoding is the same) |
| 1 | paths: `1`, or `2` with residual compensation |
| 4 | rows `d_out` (must equal `shape[0]`) |
| 4 | columns `d_in` (must equal `shape[1]`) |
| 4 | rank `r`, `1 ≤ r ≤ min(d_out, d_in)` |
| per path | `h`: `d_out` × FP16 · `g`: `d_in` × FP16 · `l`: `r` × FP16 · `Ub`: ⌈`d_out·r`/8⌉ bytes · `Vb`: ⌈`d_in·r`/8⌉ bytes |

The sign matrices are packed row-major (`Ub[i][k]` is bit `i·r + k`), most significant bit first.
A set bit is `+1`, a clear bit `−1` (`sign(0) = +1`), and the last byte is padded with clear bits.

Decoding writes the 8-byte header length, the verbatim JSON header and then the segments in order.
Each LittleBit segment is reconstructed as `Σ diag(h)·Ub·diag(l)·Vbᵀ·diag(g)` in double precision,
then rounded to the tensor's dtype (round-to-nearest-even for `F16` and `BF16`).

## Cost

Per matrix and per path: the randomized SVD costs about `(2q + 2)·d_out·d_in·(r + 10)` (q = 4 power
iterations), Joint-ITQ about `T·(d_out + d_in)·r²` plus `T` Jacobi SVDs of size `r × r`, and each
optimisation step about `3·d_out·d_in·r` (weight objective) or `3·N·(d_out + d_in)·r` (output
objective, `N` calibration rows). Large matrices at high ranks take minutes each. `Steps = 0`
skips the optimisation.
