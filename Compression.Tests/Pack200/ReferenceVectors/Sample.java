package demo;

import java.lang.annotation.*;
import java.util.*;
import java.util.function.*;

@Retention(RetentionPolicy.RUNTIME) @interface Tag { String value() default "x"; int[] n() default {1, 2}; Class<?> c() default Object.class; RetentionPolicy p() default RetentionPolicy.CLASS; Inner inner() default @Inner(d = 2.5, f = 1f, l = 7L); }
@Retention(RetentionPolicy.RUNTIME) @interface Inner { double d(); float f(); long l(); }
@Retention(RetentionPolicy.CLASS) @interface Hidden { byte b() default 3; char c() default 'q'; boolean z() default true; short s() default -4; }
@Retention(RetentionPolicy.RUNTIME) @Target({ElementType.TYPE_USE, ElementType.TYPE_PARAMETER}) @interface Use { int value() default 0; }

@Tag(value = "class", n = {}, c = String[].class) @Hidden
public class Sample<@Use(1) T extends @Use(2) Comparable<T>> extends ArrayList<@Use(3) T> implements Runnable {
  public static final int I = 123456789;
  public static final long J = 0x123456789ABCDEFL;
  public static final double D = Math.PI;
  public static final float F = Float.MIN_VALUE;
  public static final String S = "umlaut \u00e4\u20ac \0 end \ud83d\ude00";
  static final byte B = -7;
  static final char C = '\uffff';
  static final boolean Z = true;
  @Deprecated @Tag protected transient volatile Map<String, List<? super T>> map;
  private int counter;

  public Sample(int a, long b) throws java.io.IOException, IllegalStateException { super(a); this.counter = (int) b; }
  Sample() { this.counter = 1; }

  @Override public void run() {
    Supplier<String> s = () -> "lambda " + this.counter;
    Function<Integer, int[]> f = int[]::new;
    Runnable r = super::clear;
    r.run();
    System.out.println(s.get() + f.apply(3).length + S);
  }

  static int tables(int x) {
    switch (x) { case 1: return 10; case 2: return 20; case 3: return 30; default: }
    switch (x) { case -1000: return 1; case 5: return 2; case 100000: return 3; default: return I ^ x; }
  }

  static int strings(@Tag("p") String s, @Hidden int unused) {
    switch (s) { case "Aa": case "BB": return 1; case "zz": return 2; default: return s.length(); }
  }

  double maths(double a, float b, long c, short d) {
    int[][][] cube = new int[2][3][];
    cube[1][2] = new int[] {40000, -40000, 200, 5};
    String[] names = new String[4];
    Object o = names;
    if (o instanceof String[]) names = (String[]) o;
    double sum = 0;
    outer:
    for (int i = 0; i < 1000; i += 300) for (long l = c; l > 0; l >>= 3) { if (l == 77L) continue outer; sum += l * D * F + J; }
    try { synchronized (this) { this.counter += 200; sum /= this.counter; } }
    catch (ArithmeticException | NullPointerException e) { throw new IllegalStateException(e); }
    finally { this.counter--; }
    @Use(9) String local = new @Use(8) String("q");
    return sum + b + d + local.length() + Sample.class.hashCode() + names.length;
  }

  <E extends @Use(4) Exception> void generic(@Use(5) E e) throws @Use(6) E { List<@Use(7) String> l = new ArrayList<@Use(10) String>(); if (l.size() > 5) throw e; }

  static int wide() {
    long v0 = 0; v0++;
    long v1 = 1; v1++;
    long v2 = 2; v2++;
    long v3 = 3; v3++;
    long v4 = 4; v4++;
    long v5 = 5; v5++;
    long v6 = 6; v6++;
    long v7 = 7; v7++;
    long v8 = 8; v8++;
    long v9 = 9; v9++;
    long v10 = 10; v10++;
    long v11 = 11; v11++;
    long v12 = 12; v12++;
    long v13 = 13; v13++;
    long v14 = 14; v14++;
    long v15 = 15; v15++;
    long v16 = 16; v16++;
    long v17 = 17; v17++;
    long v18 = 18; v18++;
    long v19 = 19; v19++;
    long v20 = 20; v20++;
    long v21 = 21; v21++;
    long v22 = 22; v22++;
    long v23 = 23; v23++;
    long v24 = 24; v24++;
    long v25 = 25; v25++;
    long v26 = 26; v26++;
    long v27 = 27; v27++;
    long v28 = 28; v28++;
    long v29 = 29; v29++;
    long v30 = 30; v30++;
    long v31 = 31; v31++;
    long v32 = 32; v32++;
    long v33 = 33; v33++;
    long v34 = 34; v34++;
    long v35 = 35; v35++;
    long v36 = 36; v36++;
    long v37 = 37; v37++;
    long v38 = 38; v38++;
    long v39 = 39; v39++;
    long v40 = 40; v40++;
    long v41 = 41; v41++;
    long v42 = 42; v42++;
    long v43 = 43; v43++;
    long v44 = 44; v44++;
    long v45 = 45; v45++;
    long v46 = 46; v46++;
    long v47 = 47; v47++;
    long v48 = 48; v48++;
    long v49 = 49; v49++;
    long v50 = 50; v50++;
    long v51 = 51; v51++;
    long v52 = 52; v52++;
    long v53 = 53; v53++;
    long v54 = 54; v54++;
    long v55 = 55; v55++;
    long v56 = 56; v56++;
    long v57 = 57; v57++;
    long v58 = 58; v58++;
    long v59 = 59; v59++;
    long v60 = 60; v60++;
    long v61 = 61; v61++;
    long v62 = 62; v62++;
    long v63 = 63; v63++;
    long v64 = 64; v64++;
    long v65 = 65; v65++;
    long v66 = 66; v66++;
    long v67 = 67; v67++;
    long v68 = 68; v68++;
    long v69 = 69; v69++;
    long v70 = 70; v70++;
    long v71 = 71; v71++;
    long v72 = 72; v72++;
    long v73 = 73; v73++;
    long v74 = 74; v74++;
    long v75 = 75; v75++;
    long v76 = 76; v76++;
    long v77 = 77; v77++;
    long v78 = 78; v78++;
    long v79 = 79; v79++;
    long v80 = 80; v80++;
    long v81 = 81; v81++;
    long v82 = 82; v82++;
    long v83 = 83; v83++;
    long v84 = 84; v84++;
    long v85 = 85; v85++;
    long v86 = 86; v86++;
    long v87 = 87; v87++;
    long v88 = 88; v88++;
    long v89 = 89; v89++;
    long v90 = 90; v90++;
    long v91 = 91; v91++;
    long v92 = 92; v92++;
    long v93 = 93; v93++;
    long v94 = 94; v94++;
    long v95 = 95; v95++;
    long v96 = 96; v96++;
    long v97 = 97; v97++;
    long v98 = 98; v98++;
    long v99 = 99; v99++;
    long v100 = 100; v100++;
    long v101 = 101; v101++;
    long v102 = 102; v102++;
    long v103 = 103; v103++;
    long v104 = 104; v104++;
    long v105 = 105; v105++;
    long v106 = 106; v106++;
    long v107 = 107; v107++;
    long v108 = 108; v108++;
    long v109 = 109; v109++;
    long v110 = 110; v110++;
    long v111 = 111; v111++;
    long v112 = 112; v112++;
    long v113 = 113; v113++;
    long v114 = 114; v114++;
    long v115 = 115; v115++;
    long v116 = 116; v116++;
    long v117 = 117; v117++;
    long v118 = 118; v118++;
    long v119 = 119; v119++;
    long v120 = 120; v120++;
    long v121 = 121; v121++;
    long v122 = 122; v122++;
    long v123 = 123; v123++;
    long v124 = 124; v124++;
    long v125 = 125; v125++;
    long v126 = 126; v126++;
    long v127 = 127; v127++;
    long v128 = 128; v128++;
    long v129 = 129; v129++;
    long v130 = 130; v130++;
    long v131 = 131; v131++;
    long v132 = 132; v132++;
    long v133 = 133; v133++;
    long v134 = 134; v134++;
    int late = 5; late += 1000; late++; long big = late; return (int) (big + late);
  }

  interface Shape { default int area() { return Shape.zero(); } static int zero() { return 0; } }
  static class Square implements Shape { public int area() { return Shape.super.area() + 1; } }
  enum Color { RED { int k() { return 1; } }, GREEN; int k() { return 0; } }
  class Member { int up() { return counter; } class Deep { int up2() { return counter + Member.this.up(); } } }
  static Object anonymous() { class Local { } return new Object() { public String toString() { return new Local().toString(); } }; }
  static native int nat(int a);
  strictfp static float strict(float a) { assert a > 0; return a % 3; }
}
