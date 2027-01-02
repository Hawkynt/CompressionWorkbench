# Maintenance mechanisms and write capability

How the maintenance operations are provided, and what a read-write claim is allowed
to mean. The operations themselves — compress, canonicalize, repack, sort entries,
defrag, change geometry, shrink, purge, wipe and the `compact` composite — are defined
once in [`ARCHIVE-MODEL.md`](ARCHIVE-MODEL.md) &rarr; *The maintenance operations*,
together with the interface that unlocks each. This page is the half that does not fit
a table: how a shell asks which of them a format offers, why so few formats need bespoke
code, and the rule that decides when an operation — or `CanModify` — may be advertised.

Per-format coverage is not here. It is in the package READMEs, rendered from the
descriptors — see [the end of this page](#where-the-per-format-coverage-lives).

## Asking what a format offers

`Compression.Registry.MaintenanceCapabilities` is the one query, and it answers from the
interfaces a descriptor implements — never from a name, a category or a creation option:

```csharp
MaintenanceProfile profile = MaintenanceCapabilities.Describe(descriptor); // or Describe("Fat")
profile.Supports(MaintenanceCapability.SortDirectoryEntries);   // FAT, exFAT
profile.Supports(MaintenanceCapability.DefragmentExtents);      // in-place extent mover present
profile.Supports(DefragFeature.CarveHole | DefragFeature.AscendingOrder); // modes it honours
profile.GeometryOptions;                                         // keys reconfigure may set
```

`Compression.Lib.MaintenanceOperations.Describe(path)` does the same for a file, and
`MaintenanceOperations.Compress / Canonicalize / Repack / SortDirectoryEntries` run the
operations on files (atomically; the output may be the input). `cwb maintenance <file>`
prints the profile. A shell enables exactly what the profile lists — operations and defrag
modes alike — and treats `NotSupportedException` from anything else as "this format does
not do that".

| `MaintenanceCapability` | Backed by | Realised by (this repository) |
|---|---|---|
| `Compress` | `ICompressionOptimizable` (`CanOptimizeCompression`) | 36 single-stream codecs through the decode → best-encode → decode-again default; gzip carries its member header across and refuses multi-member files; compound tar re-encodes only the outer stream; ZIP re-deflates entries from its own directory (`ZipRawRewriter`), copying encrypted, ZIP64 and non-Deflate entries verbatim; 7z recompresses as one LZMA2 block, carrying modification, creation and access times and attributes, and refuses encrypted archives or headers with properties it does not interpret (anti-items, start positions, archive properties). Stream formats whose header carries a file name, time or mode (lzop, Squeeze, Crunch, KWAJ, SZDD) do not claim it. |
| `Canonicalize` | `IArchiveCanonicalizable` | every `IFileInternalChunkMover` (MP4, Matroska, AVI, WAV, MP3, PNG), JPEG metadata order, MacBinary |
| `Repack` | `IArchiveRepackable` | ZIP: every entry the central directory lists copied byte for byte, holes dropped; a non-zero preamble (self-extractor stub) is refused |
| `SortDirectoryEntries` | `IFilesystemDirectoryOrderer` | FAT12/16/32, exFAT |
| `DefragmentExtents` | `IArchiveDefragmentable` + `IFilesystemBlockMover` (on the descriptor or named by `[FilesystemBlockMover]`) | every in-place mover; modes from `SupportedDefragFeatures` |
| `ChangeGeometry` | `ILayoutOptimizable.RelayoutPreservesEverything` + options tagged `IsAllocationGeometry` | none yet — see below |
| `Shrink`, `Purge`, `WipeUnused`, `Scramble` | `IArchiveShrinkable`, `IArchivePurgeable`, `IWipeEmpty`, `IFilesystemScrambleable` | as before |

Every staged result is verified before it is kept: the same `ArchiveSemanticManifest`
(paths, kinds, lengths, SHA-256, modification times, link targets, container properties)
for a container, the same decoded bytes for a single stream (`MaintenanceVerbs`). The
in-place sort journals its writes and rolls them back on any mismatch
(`DefragContentGuard.RunVerifiedInPlace`). Both checks see what the format's reader
reports; the evidence matrix below covers what it does not.

**Change geometry is offered by no format.** The generic relayout extracts to a folder and
creates a new volume, and the create API carries a path, the bytes and a modification time.
On a real volume that drops the label, serial, attributes, owners and folder times — the
evidence matrix shows it for ext, FAT, exFAT and NTFS — so `RelayoutPreservesEverything`
defaults to false and `cwb reconfigure` refuses with the image untouched. A format earns the
capability with a relayout that carries its whole metadata, set explicitly on its descriptor.

## Default-mechanism rollout

Most maintenance verbs no longer require bespoke per-format code. The capability
interfaces carry **default implementations** backed by a verified, round-trip-checked
extract → re-create engine (`Compression.Registry.RebuildVerb`):

- **`IArchiveShrinkable.Shrink`** — default rebuild (auto-fit / tight-pack); never
  grows, never throws, never corrupts (emits the original unchanged if the rebuild
  isn't smaller or fails). Filesystems with metadata the rebuild cannot carry
  (ext, FAT, NTFS, …) override it with an in-place trimmer or do not offer it.
- **`IArchiveDefragmentable.Defragment`** — default verified in-place rebuild, for
  containers whose rebuild is lossless. The major filesystems defragment in place
  through the planner and refuse what it cannot lay out.
- **`IArchiveModifiable.Add` / `Remove`** — default verified extract→edit→re-create;
  `Remove(all)` is the **purge** verb. Two things the purge has to know about the
  container it is emptying, because neither is a defect of the verb:
  - **Rendered entries.** A reader may publish views of the container itself — a
    whole-image entry, a metadata rendering, a raw superblock or log dump, an index
    the format keeps for its own use. Asking the modifier to drop one is meaningless
    and finding one afterwards proves nothing. They are told apart from user data by
    what a descriptor declares through `ISyntheticEntryNames` plus what an empty
    container of the same format still lists, and that reference container is built
    only once a plain attempt has tripped over one.
  - **A narrower native namespace.** A descriptor's own modifier may address sectors
    or blocks where its reader lists files (BIN/CUE, CDI, MDF, NRG, CSO). The verb is
    still reachable there through the same extract → drop → re-create rebuild, which
    is tried before a purge is reported impossible.

  **`IArchivePurgeable.CanPurgeToEmpty`** is the one honest way out: `false` says the
  container mandates at least one member, so there is no empty instance for a purge to
  leave behind — a ZPAQ needs a block, an OVA a disk or descriptor, a Wrapster its
  payload, an NDS ROM a NitroFS. Those still add and remove individual entries; only
  the empty end state does not exist, and the verb says so instead of writing
  something its own reader rejects.

**`IFilesystemScrambleable.Scramble`** is the exception that proves the pattern: it
has no default and no rebuild behind it. A rebuild lays a volume out contiguously,
which is the opposite of what the verb asks for, so a descriptor that cannot scatter
in place refuses and names what stopped it rather than reporting success. It exists
so the defragmenter can be tested against a volume that is genuinely fragmented —
nothing else in the public surface produces one.

**`IFilesystemPlaceable.PlaceFileAt`** follows scramble's precedent for the same
reason. It takes two things no defragmentation takes — which owner, and where — so a
`DefragMode` carrying them would be an operation reachable by a mis-set enum value on
a method whose name means something else. It shares *carve-hole*'s eviction rather
than repeating it: carving clears a region and leaves it empty, placement clears the
same way and then lays the owner down there. There is no rebuild behind it either —
a rebuild lays the volume out in directory order, which is not the order that was
asked for.

**Ascending order** (`DefragMode.AscendingOrder`) is the weaker goal both verbs
promise: over an owner's own blocks in logical order, `block(n) > block(n-1)`, so a
sequential read never seeks backwards. `AscendingBlockOrder` states it as a checkable
property rather than a comment, and the fixtures assert it after a placement and after
an ordinary defragmentation — a partial success is only worth having if the pieces are
in the right order. It was expected to be a way around movers that lack
`SupportsHeldRuns`; measured, it is not. It needs holding *more* often than packing
does, because packing vacates space as it sweeps forward while sorting an owner in
place has nothing spare. What it buys is cost: about a third of the bytes, because it
touches only the blocks that are actually out of order.

A filesystem descriptor therefore gains shrink / defrag / purge by simply declaring
the interface (it already implements `IArchiveFormatOperations` + `IArchiveCreatable`).
Bespoke in-place implementations still override the default for efficiency. Coverage
is guarded by the registry-parametrised `Generic{Shrink,Defrag,Purge}RoundTripTests`
under `Compression.Tests/Operations/`. For every creatable claimant they build the
same conservative one-payload probe, invoke the advertised verb, and identify that
payload through the descriptor's own entry reader by SHA-256 rather than by filename,
so single-stream and entry-renaming formats are exercised too. `NotSupportedException`,
another runtime refusal, an unreadable result, or a dropped entry is a test failure —
an advertised operation is not allowed to turn refusal into green CI.

Whether the reader can hand the planted payload back *at all* is a property of the
create/read path rather than of the verb, so the probe establishes it before the verb
runs instead of assuming it. A container that rasterises files into disk tracks,
transcodes them, or re-frames them as a message cannot return them verbatim; it is
still held to executing the verb and to keeping every entry its reader listed, and the
byte-for-byte clause applies wherever the payload was retrievable to begin with. The
only way a format leaves the suite entirely is by declaring, through
`IArchiveWriteConstraints`, that the probe payload is not a legal member — an
undeclared create refusal fails.

- **`ILayoutOptimizable`** carries the same kind of default — a verified rebuild
  honouring `LayoutRebuildOptions` geometry — guarded by
  `GenericLayoutOptimizableTests`. Creatable claimants must successfully analyse and
  rebuild the standard probe, with byte-identical payloads afterwards. That default
  needs a creator to write the new volume with, so declaring the interface is not by
  itself a re-lay: a descriptor may implement it purely to publish its geometry
  analysis, as ReFS does. The Layout column of the support matrix reports the rebuild
  rather than the interface, and is the count of how far this reaches.
- **`reconfigure`** (`Compression.Lib.ReconfigureOperation`, `cwb reconfigure --set
  Key=Value`) is the change-geometry operation. It accepts only keys a schema tags
  `IsAllocationGeometry`, runs only where the format's relayout keeps everything, and keeps
  a result only when the manifest matches — so today it refuses everywhere (see above).
- **NTFS per-file compression**: the `Compression` create option (`Off`/`LZNT1`)
  stores files in a compressed `$DATA` attribute; small files stay resident in the MFT.
- **Creation-option schemas** (`IFormatOptionsSchema`) now cover **75 of 89** creatable
  filesystems (was 43; Ufs gained a `VolumeLabel` → `fs_volname` knob, and PS1 memory
  cards expose their bank count). The remaining 14 —
  Bfs, Coherent, CramFs, DragonFs, G64, Hpfs, MinixFs, Msa, Qnx4, Qnx6, Vdfs, Xenix,
  Yaffs2, ZxScl — are intentionally schema-less for concrete reasons, not laziness:
  - **Coherent** — `s_fname`/`s_fpack` are the format's only *detection signature*
    (`"noname"/"nopack"`); a volume with other names is read, but only when the format is named.
  - **MinixFs** — no volume label; block size is standard-fixed at 1024 (mainstream
    `mkfs.minix`), and non-1024 minix v3 is frequently unmountable.
  - **Hpfs** — HPFS stores no volume label as a simple field; it'd be a structural feature.
  - **CramFs** — non-standard superblock root-inode offset; adding the spec `name[16]`
    is a layout correction (regression risk), not a knob.
  - The rest (Bfs, DragonFs, G64, Msa, Qnx4/6, Vdfs, Xenix, Yaffs2, ZxScl) are
    fixed-geometry / detection-constrained writers with no user-tunable on-disk field.
  No fake/no-op knobs are exposed; every published option is verified by a per-format
  test that the knob takes effect on disk.

## Write capability — WORM vs R/W (an honesty rule)

Write capability is the four-level scale of `Compression.Registry.FormatCapabilities`
— unsupported, read-only, WORM, R/W — tabulated in
[`ARCHIVE-MODEL.md`](ARCHIVE-MODEL.md) &rarr; *Read / WORM / Read-Write model*.
What follows is the part that decides which level a descriptor may claim.

**R/W means a working modify on an existing container that keeps everything the format
carries.** The edit may be byte-preserving in place or may relayout the container (moving
existing data) — but a relayout is honest R/W only when it is *lossless*: names, contents,
directories (empty ones too), owners, modes/attributes, timestamps, symlinks and hard links,
extended attributes, the volume label / serial / UUID, the compression choice and the volume's
size. A rebuild that quietly drops any of that is WORM pretending to be R/W, and a self
round-trip cannot see it — our own writer never produced those things in the first place.

> **`CanModify` is advertised only when the existing-instance edit path is proven lossless
> against a container the real tools made.** An operating system mounting a filesystem
> read-only does not make an offline image editor WORM, but neither does having a rebuild make
> it R/W. Where a case cannot be done without loss the verb refuses with
> `NotSupportedException` and leaves the container byte for byte as it was — the same answer
> the maintenance window and the CLI already treat as "this format does not do that".

The same rule applies to the maintenance verbs. **Defragment** keeps the image size and every
byte and attribute of every file; a layout the in-place planner cannot reach is refused
(`DefragPlanner.PlanOrRefuse`, `DefragContentGuard` with a refusing fallback), and a layout
option the format would otherwise ignore — interleave, metadata placement, a layout template,
a mode it does not implement — is refused up front by `DefragSupport.Require` rather than
silently dropped. **Shrink** trims in place or is not advertised. **Wipe** zeroes only what the
layout map proves free; every map reports every allocated byte (a directory index, a named
stream, a continuation area, a boot image, data past the volume) or reserves what its
allocation bitmap marks in use and nothing claimed.

`Compression.Tests.Operations.WriteCapabilityHonestyTests` enforces the deterministic half:
every `CanModify` claimant's ops must implement `IArchiveModifiable`. The evidence half is
`Compression.Tests.Maintenance.MaintenancePreservesRealVolumesTests`: it formats reference
volumes with `mkfs.*`, fills them through the kernel driver (libguestfs), runs every verb and
compares a manifest read back through the same driver — names, types, modes, owners, sizes,
times, link targets and counts, xattrs, digests, label, UUID, and DOS attributes via `mattrib`
— and runs the reference checker. Its table is the evidence matrix below. For the
directory sort it also reads the kernel's `readdir` order back and requires name order in
the root and in a subfolder — the preservation check alone would pass a sort that did
nothing.

### Evidence matrix (reference volumes made by the real tools)

`P` = in place, nothing else changed, reference checker clean. `R` = refused, image
untouched. Wipe, shrink and sort are in place; defrag and sort keep the image size.

| Format (tool) | add root | add nested | remove root | remove nested | pack start / end / fill | carve | ascending | interleave | metadata front | wipe | shrink | sort entries | compress / repack / reconfigure | checker |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| ext4, ext2 (`mkfs.ext*`) | P | P | P | P | P | P | P | R | P | P | P | R | R | `e2fsck -fn` |
| FAT16, FAT32 (`mkfs.vfat` + `mtools`) | P | P | P | P | P | P | P | P (FAT16) / R (FAT32: move budget) | P | P | P | P | R | `fsck.vfat -n` |
| NTFS (`mkfs.ntfs`) | P | P | P | P | P | P | P | R | P | P | P | R | R | `ntfsfix -n` |
| exFAT (`mkfs.exfat`) | P | R | P | R | P | P | R | R | P | P | not offered | P | R | `fsck.exfat -n` |
| ISO 9660 + RR + Joliet (`xorriso`) | P | R | P | R | P | R when it does not fit | R | R | R | P | not offered | kernel mount, `xorriso` |
| 7z (`7z a -snl`, `-mtc=on -mta=on`, attributes) | P (metadata-preserving rewrite when the in-place adder declines) | P | P | P | — (not offered) | — | — | — | — | P | — | — | compress P | `7z t`, `7z l -slt` |

Demoted (no `CanModify`, no shrink): **XFS**, **Btrfs** (the in-place adders corrupt volumes
made by `mkfs.xfs` / `mkfs.btrfs`; removal only ever existed as a rebuild with a new UUID, no
label, zero timestamps), **SquashFS** (every edit converted the compression to gzip and dropped
owners, modes, times, symlinks and xattrs). Their in-place defrag stays, guarded, and refuses
otherwise. For XFS that is every volume this library did not write: the pass knows neither
freelists nor trees of several blocks nor reverse maps, and `xfs_repair` called the result corrupt. 7z edits carry every entry's modification, creation and access time and attributes across, in place and in the rewrite (`SevenZipEditLosslessTests` compares `7z l -slt` before and after); a header holding properties the codec does not interpret — the anti-items of a 7-Zip update archive — is refused untouched. **ZIP, 7z, TAR** no longer offer defragment: an archive has no free-space layout, and
the repack kept only names and bytes.

Btrfs defragments only volumes this library wrote: the pass knows neither second copies nor
checksums of data nor trees of several blocks. `wipe-empty` takes what is free from the extent
tree and refuses a volume that is damaged or has a log; before, it erased the extent tree of
volumes made by `mkfs.btrfs`.

F2FS takes what is free from the segment table of the newest checkpoint, its journal included, and
refuses a volume that is damaged, lies on several devices or has files synced after that
checkpoint; before, `wipe-empty` erased the files of volumes Linux had written to. Edits and
defragmentation are refused on volumes this library did not write: they know only the first copy
of the tables, and neither links nor attributes. Each edit writes a checkpoint built from the
tables, with empty journals, because an entry left behind in a journal overrides the table.

UDF takes what is free from the space bitmap or table of the partition, compares it with every
block the files and structures use, and refuses a volume that is damaged, was not unmounted
cleanly, names no space set or also holds an ISO 9660 file system; before, `wipe-empty` erased the
files of volumes with blocks other than 2048 bytes and the continued allocation descriptors of the
rest. Edits and defragmentation are refused on volumes this library did not write: they do not
keep the bitmap up to date, and the rebuild kept neither links nor free space.

JFS takes what is free from its block map, which is compared with everything the inodes own. As
there are no checksums, a volume counts as damaged when the block map, the inode map, the folders
and what each inode counts do not agree; such a volume is not wiped, nor is one that was not
unmounted cleanly. Edits and defragmentation are refused on volumes this library did not write:
they know only the places its own writer uses, and defragmentation left block maps `jfs_fsck`
rejects. With more than about 30 MiB of files an edit lays the volume out again, for the same reason.

NILFS2 takes what is in use from the usage counts of its segments, so earlier checkpoints and
snapshots survive a wipe. No block is used before the checksum of the log it lies in was checked.
A volume with a damaged log is not wiped, nor is one that holds data flushed after its newest
checkpoint; before, Linux could not mount some of its own volumes any more after `wipe-empty`.
An edit writes what the Linux driver would: the changed blocks, maps and tables as a new checkpoint
in free segments at the end of the log, and the superblocks last. It works on volumes of any maker,
keeps links, earlier checkpoints and snapshots, and is refused where a wipe is. The volume grows only
when no segment is free; nothing is cleaned, which the cleaner of Linux can do afterwards.
Defragmentation and shrinking write a volume anew, and only one that was never mounted for writing,
because links, owners and snapshots would be lost. On such a volume `wipe-empty` gives earlier
checkpoints up, so that removed files are gone. Volumes this library made before 2027 kept their
edits outside the log, where Linux does not see them; the next edit writes them anew once.

MINIX (all three versions) has no checksums, so what the volume says twice is compared first: blocks
with the zone bitmap, inodes with theirs, names with the link counts, as `fsck.minix` does. A volume
where they differ is not changed. Edits, defragmentation and wipes work on volumes of any maker and
leave other names of a file, links, devices, owners and times alone; before, an edit laid v1 and v2
volumes out anew and could lose every file on them. A volume is laid out anew only when its tables
are full and it holds nothing but plain files and folders of this library. Otherwise the edit is
refused. Created volumes have no free space; an edit adds blocks behind the last one.

ReiserFS (formats 3.5 and 3.6, any hash and block size) has no checksums either, so block maps, sizes,
the hashes of names, link counts and object numbers are compared with the tree. What is only in the log
is read from there, as Linux does when it mounts the volume. A volume that is damaged, was not
unmounted or has its log on another device is not changed. An edit writes the leaves it changes and the
nodes above them, keeps links, devices, owners and times, and lets a full volume grow; removing a file
removes its attributes too. Two neighbouring leaves that fit into one are joined: `reiserfsck` accepts
them, but Linux stops with a panic at the next write. Before, `wipe-empty` destroyed volumes whose
blocks are not 4 KiB long, and edits damaged or emptied most volumes of Linux. A volume is laid out anew,
by shrinking it or where its blocks cannot be moved, only if it holds nothing but plain files and
folders of this library. Created volumes have no free space.

A defragmentation leaves the free map in step with the files, and a run may land on a part of itself.
Before, the next `add` after a `defragment` wrote over live files on SysV, Xenix, TI-99, ODS-1, OpenVMS,
Human68k, PC-98, OS-9, HPFS and UFS volumes, and a run moving by less than its own length lost its chain on
exFAT, ext1, GEMDOS and MSA. SysV and Xenix build their free list anew after the last move, as `fsck -s`
does. Volumes defragmented by earlier versions are safe to edit: SysV, Xenix, TI-99, ODS-1, OpenVMS and
QNX4 check what the map calls free against what the files hold before they allocate. An `add` also no
longer takes the blocks of files over 10 KiB on Xenix, the occupied clusters of OpenVMS volumes over
32 MiB or the directory track of TRSDOS disks with 18 sectors to a track, and removing one of two names
of a file on SysV and Xenix keeps the contents for the other.

System V and Xenix volumes of any maker are edited, defragmented and wiped where they lie; links, devices,
owners and times stay. Before, every edit wrote the superblock in a layout no other system has, and
`wipe-empty` cleared the blocks that hold the list of free blocks, so that the free space was lost. Volumes
of earlier versions get a right superblock with the next change. A volume whose link counts, folders, blocks
and free list contradict each other is not changed; a free list that only misses blocks or cannot be followed
is built anew. Coherent and UNIX V7 volumes are handled the same way, V7 in either byte order; before, no
original Coherent volume was read at all and V7 volumes could not be changed. The layout, its sources and the volumes it was measured on are in
[SYSV-ON-DISK.md](SYSV-ON-DISK.md).

QNX4 volumes of any maker are edited, defragmented and wiped where they lie, with folders, links, long names and
files in many pieces. Before, an `add` wrote its root folder and bitmap to fixed blocks, which left original volumes
unreadable, and created volumes were refused by QNX itself. A removed name leaves a mark in its record,
because QNX takes an empty record for the end of the folder. A volume grows in place only as far as its bitmap
reaches; beyond that it is laid out anew if it loses nothing by that, else the edit is refused.

### R/W realisation per format

- **In place, verified against the real tools' volumes** (see the matrix): ext2/3/4, FAT12/16/32,
  NTFS, exFAT (root directory), ISO 9660 (root directory).
- **In place, verified through the kernel driver on our volumes and on `mkfs.ocfs2 -M local`
  volumes filled through it**: OCFS2 — files added, replaced and removed anywhere in a tree of
  inline directories (missing directories made inline), single-run files defragmented, the free
  tail trimmed by shrink (label, UUID and every file kept); `fsck.ocfs2 -fn` clean before and after
  a kernel read-write mount (`Ocfs2KernelMountTests`). Extent-backed directories, shared extents,
  files with extent trees (for removal) and a full volume are refused; nothing is rebuilt.
- **In place, checked with the reference checker on `mkfs.hfsplus` volumes (`-J`, `-s`) and
  on the hdiutil volume from keramics** (there is no HFS+ kernel driver to fill one with):
  HFS+ — files added, replaced and removed at any path, compressed and with extended
  attributes, across node splits and B-tree growth; `fsck.hfsplus -fn` clean and libfshfs
  reading every file back. Hard links and journals holding transactions are refused.
- **In place, verified through the kernel driver on volumes Linux filled and on our own**: NILFS2 —
  files added, replaced and removed at any path, hard links and snapshots kept; Linux mounts, reads,
  writes and cleans the result (`Compression.Tests/Nilfs2/ReferenceVectors/generate-in-vm.sh`).
- **In place, verified through the kernel driver on volumes Linux filled**: ReiserFS — files added,
  replaced and removed at any path, blocks moved, on volumes of every hash, both formats and blocks of
  1, 2 and 4 KiB; Linux reads the result, writes to it and deletes from it
  (`Compression.Tests/ReiserFs/ReferenceVectors/generate-in-vm.sh`).
- **In place, verified through the kernel driver on volumes Linux filled and on original diskettes**:
  System V, Xenix, Coherent and UNIX V7 — files added, replaced and removed at any path, blocks moved; Linux reads the result
  and, where its driver does not damage the kind itself, writes to it
  (`Compression.Tests/SysV/ReferenceVectors/generate-in-vm.sh`).
- **In place, verified against our own writer's output only** (not yet against the real tools'
  volumes): GEMDOS, GS/OS, HFS, APFS, F2FS, JFS, UFS, UDF, JFFS2/YAFFS2/UBIFS, the CVF
  family, the retro disk formats, PS1 memory cards, and the in-place archive editors (ZIP family,
  TAR, AR, CPIO, XAR, LZH/LHA, ARJ, ZOO, PDF), the sector-image editors and the disk-image
  containers that delegate to an inner filesystem.
- **Relayout / re-pack, not yet re-verified for losslessness**: GFS2, Stacker,
  CramFS, EROFS, CAB, RAR, and every descriptor relying on the default `IArchiveModifiable`
  rebuild. `RebuildVerb.EditViaRebuild` round-trips names and bytes through a temporary folder
  and keeps nothing else, so a format whose container carries more than that is a demotion
  candidate until shown otherwise.

### Stays WORM (create-only)

- **Wim**, **Swm** — checksum-record archives kept create-only: there is no in-place
  editor, and an append-style edit would corrupt the cross-referencing checksum chain
  (see `ChecksumRecordArchiveReadOnlyContractTests`).
- **Wrapster**, **Ova** — the public writer profile provides no existing-instance member edit.
- **XFS**, **Btrfs**, **SquashFS** — see above.

## Where the per-format coverage lives

A support table belongs to the package that ships the code it describes, so
there is no coverage matrix on this page.

- **Filesystems and disk-image containers** — the support matrix in
  [`Hawkynt.FileFormats.FileSystems/README.md`](../Hawkynt.FileFormats.FileSystems/README.md).
  Its Compact, Defrag, Sort, Wipe, Shrink, Geometry and Purge columns are rendered from
  the descriptors by `Compression.Tests/Documentation/FilesystemSupportMatrix.cs`
  and re-derived on every build, so a cell that stops matching the code fails
  rather than misleading a reader.
- **Archives** — the *Maintenance* column of
  [`Hawkynt.FileFormats.Archives/README.md`](../Hawkynt.FileFormats.Archives/README.md).
- **Whatever is loaded right now** — `cwb formats`, and `cwb maintenance <file>` for one
  file's operations, both answering from the live registry that the two tables are
  checked against.
