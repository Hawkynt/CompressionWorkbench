/* Test program for Courgette patch vectors (CompressionWorkbench). VERSION selects the edit. */
#include <stdio.h>
#include <string.h>

static const char *names[] = {"alpha", "beta", "gamma", "delta", "epsilon",
#if VERSION > 1
  "zeta", "eta",
#endif
  "theta"};

static int table[64];

static int mix(int a, int b) {
  return (a * 31) ^ (b + 7);
}

static int fold(const char *s) {
  int h = 0;
  while (*s)
    h = mix(h, *s++);
  return h;
}

#if VERSION > 1
static int extra(int x) {
  int i, r = 0;
  for (i = 0; i < x; ++i)
    r += mix(i, x);
  return r;
}
#endif

int (*hooks[])(int, int) = {mix, mix};

int main(int argc, char **argv) {
  int i, total = 0;
  for (i = 0; i < (int)(sizeof names / sizeof names[0]); ++i) {
    table[i] = fold(names[i]);
    total += hooks[i & 1](table[i], i);
  }
#if VERSION > 1
  total += extra(argc + 3);
#endif
  printf("%d %s\n", total, argc > 1 ? argv[1] : "none");
  return total & 1;
}
