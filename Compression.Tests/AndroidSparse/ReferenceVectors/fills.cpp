// fills.cpp: an image with data, fills, a hole and a CRC32 chunk, written by libsparse itself; no tool of AOSP's asks it for that.
// In a checkout of system/core/libsparse, with libbase's headers:
//   g++ -std=c++20 -Iinclude -I. fills.cpp output_file.cpp sparse.cpp backed_block.cpp sparse_err.cpp sparse_read.cpp sparse_crc32.cpp -lbase -lz -o fills
//   ./fills fills.simg
#include <fcntl.h>
#include <sparse/sparse.h>
#include <cstdio>
#include <cstring>
int main(int argc, char** argv) {
  static char data[4096];
  for (int i = 0; i < 4096; ++i) data[i] = "libsparse "[i % 10];
  sparse_file* s = sparse_file_new(4096, 9 * 4096);
  if (sparse_file_add_data(s, data, 4096, 0) || sparse_file_add_fill(s, 0xA5A5A5A5, 3 * 4096, 1) ||
      sparse_file_add_fill(s, 0, 2 * 4096, 4) || sparse_file_add_data(s, data, 4096, 8)) return 1;
  int fd = open(argv[1], O_CREAT | O_TRUNC | O_WRONLY, 0644);
  return sparse_file_write(s, fd, false, true, true) ? 2 : 0;
}
