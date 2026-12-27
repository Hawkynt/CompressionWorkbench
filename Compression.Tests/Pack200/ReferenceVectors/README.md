# Pack200 reference vectors

Archives the JDK's own `pack200` wrote and what its `unpack200` makes of them. Temurin 11.0.33.1+1 on
Linux x64; `make.sh` rebuilds everything from the Java sources here.

| File | Content |
|---|---|
| `default.pack.gz` | `Sample.java`: every operand form of the bytecode bands, annotations and type annotations, lambdas, nested classes, a resource, an empty folder |
| `effort9.pack` | the same with `-E9`, which uses the secondary band codings most |
| `stripped.pack` | the same with `-G -O`: no debug attributes, no file order |
| `layouts.pack` | the same with attribute layouts the archive defines itself, two of them recursive |
| `nested.pack` | `nested-old` compiled, then its users replaced by `nested-new`: classes that disagree about nested classes |
| `unpack200.txt` | archive, SHA-256, size and name of every file `unpack200` wrote, in order |
