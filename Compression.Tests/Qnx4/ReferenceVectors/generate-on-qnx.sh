#!/bin/ksh
# Makes the two volumes of this folder on QNX 6.5.0, as root. Documentation, not a build input.
# The disk has one partition of type 77 (/dev/hd0t77), as large as the volume: 4,096 blocks for qnx65, 2,880 for qnx65-names.
#   generate-on-qnx.sh <qnx65|qnx65-names> <file with at least 101,000 random bytes>
# Then copy the partition and clear its first 512 bytes.
dinit -hqN /dev/hd0t77; mkdir -p /m; mount -t qnx4 /dev/hd0t77 /m && cd /m || exit
if [ $1 = qnx65 ]; then
  mkdir folder folder/deep empty many; echo short > short.txt; : > empty.txt; dd if=$2 of=noise.bin bs=1000 count=101 2>/dev/null
  i=0; while [ $i -lt 120 ]; do echo $i > many/file-nr-$i; let i=i+1; done
  echo 17 > seventeen-letters; echo 16 > sixteen--letters; echo 48 > nnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnn-fortyeigh; echo 47 > nnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnn-fortyeig
  echo 60 > abcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghij; mkdir klmnopqrstklmnopqrstklmnopqrstklmnopqrstklmnopqrstklmnopqrst; echo in > klmnopqrstklmnopqrstklmnopqrstklmnopqrstklmnopqrstklmnopqrst/inner
  ln noise.bin hard.bin; ln noise.bin folder/deep/hard.bin; ln -s folder/deep link; ln -s ../../short.txt folder/deep/up
  ln -s a/target/that/is/much/longer/than/forty-eight/characters/and/goes/on/for/quite/some/time far
  i=0; while [ $i -lt 70 ]; do dd if=noise.bin bs=1000 count=1 skip=$i 2>/dev/null >> p1; dd if=noise.bin bs=1000 count=1 skip=$i 2>/dev/null >> p2; echo $i >> p3; let i=i+1; done
  rm many/file-nr-2? ; mv many/file-nr-7 many/renamed-to-something-long; chmod 600 short.txt; chown 7:8 short.txt
else
  i=0; while [ $i -lt 300 ]; do echo $i > longer-name-nr-$i; let i=i+1; done
  mkdir d; i=0; while [ $i -lt 300 ]; do echo $i > d/f$i; let i=i+1; done; rm d/f*; rm longer-name-nr-2??
fi
cd /; umount /m; chkfsys -mfuP /dev/hd0t77
