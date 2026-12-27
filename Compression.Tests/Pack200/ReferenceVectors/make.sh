#!/bin/sh
# Rebuilds the Pack200 vectors: make.sh <JDK 9-13 home> <empty work directory>
# The committed files came from Temurin 11.0.33.1+1 (pack200, unpack200 and javac).
set -e
here=$(cd "$(dirname "$0")" && pwd); bin=$1/bin; mkdir -p "$2"; cd "$2"
export TZ=UTC

"$bin/javac" -encoding UTF-8 -g -parameters -d sample "$here/Sample.java"
printf 'hello resource\n' > sample/readme.txt; mkdir sample/empty
"$bin/javac" -d nested "$here"/nested-old/*.java
"$bin/javac" -d new "$here"/nested-new/*.java
cp new/U*.class nested/   # classes that disagree about the flags of O's members
for d in sample nested; do
  find $d -exec touch -d @1700000000 {} +
  (cd $d && find . -mindepth 1 | sed 's,^\./,,' | LC_ALL=C sort > ../$d.list && "$bin/jar" cfM ../$d.jar -C . $(grep -v / ../$d.list))
done

annotations='[NH[(1)]][RSHNH[RUH(1)]][TB(66,67,73,83,90)[KIH](68)[KDH](70)[KFH](74)[KJH](99)[RSH](101)[RSHRUH](115)[RUH](91)[NH[(0)]](64)[RSHNH[RUH(0)]]()[]]'
"$bin/pack200" -q "$here/default.pack.gz" sample.jar
"$bin/pack200" -q -g -E9 "$here/effort9.pack" sample.jar
"$bin/pack200" -q -g -G -O "$here/stripped.pack" sample.jar
"$bin/pack200" -q -g "$here/nested.pack" nested.jar
"$bin/pack200" -q -g "-CRuntimeVisibleAnnotations=$annotations" "-MRuntimeVisibleAnnotations=$annotations" \
  "-CNestMembers=NH[RCH]" -CNestHost=RCH -CSourceFile=RUH "-CEnclosingMethod=RQHRQNH" "-MMethodParameters=NB[RQNHH]" \
  "$here/layouts.pack" sample.jar

# What unpack200 makes of them: archive, SHA-256, size and name of every entry in order.
for p in default.pack.gz effort9.pack stripped.pack nested.pack layouts.pack; do
  "$bin/unpack200" -q "$here/$p" "$p.jar" >&2
  python3 - "$p" "$p.jar" <<'P'
import hashlib, sys, zipfile
with zipfile.ZipFile(sys.argv[2]) as z:
    for e in z.infolist():
        d = z.read(e)
        print(sys.argv[1], hashlib.sha256(d).hexdigest(), len(d), e.filename)
P
done > "$here/unpack200.txt"
