// .NET Framework 3.5 and 4.0 predate MethodImplOptions.AggressiveInlining (4.5) and
// AggressiveOptimization (.NET Core 3.0). Their runtimes ignore impl flags they do not know, so the
// attribute may carry the same values there; only the enum members are missing. A type of the same
// name in each root namespace of this repository is found before the one imported from
// System.Runtime.CompilerServices, so `[MethodImpl(MethodImplOptions.AggressiveInlining)]` compiles
// unchanged on every target framework. Compiled only for net35 and net40.

namespace Compression {
  internal static class MethodImplOptions {
    public const System.Runtime.CompilerServices.MethodImplOptions NoInlining = System.Runtime.CompilerServices.MethodImplOptions.NoInlining;
    public const System.Runtime.CompilerServices.MethodImplOptions NoOptimization = System.Runtime.CompilerServices.MethodImplOptions.NoOptimization;
    public const System.Runtime.CompilerServices.MethodImplOptions AggressiveInlining = (System.Runtime.CompilerServices.MethodImplOptions)256;
    public const System.Runtime.CompilerServices.MethodImplOptions AggressiveOptimization = (System.Runtime.CompilerServices.MethodImplOptions)512;
  }
}

namespace Hawkynt {
  internal static class MethodImplOptions {
    public const System.Runtime.CompilerServices.MethodImplOptions NoInlining = System.Runtime.CompilerServices.MethodImplOptions.NoInlining;
    public const System.Runtime.CompilerServices.MethodImplOptions NoOptimization = System.Runtime.CompilerServices.MethodImplOptions.NoOptimization;
    public const System.Runtime.CompilerServices.MethodImplOptions AggressiveInlining = (System.Runtime.CompilerServices.MethodImplOptions)256;
    public const System.Runtime.CompilerServices.MethodImplOptions AggressiveOptimization = (System.Runtime.CompilerServices.MethodImplOptions)512;
  }
}

namespace FileFormat {
  internal static class MethodImplOptions {
    public const System.Runtime.CompilerServices.MethodImplOptions NoInlining = System.Runtime.CompilerServices.MethodImplOptions.NoInlining;
    public const System.Runtime.CompilerServices.MethodImplOptions NoOptimization = System.Runtime.CompilerServices.MethodImplOptions.NoOptimization;
    public const System.Runtime.CompilerServices.MethodImplOptions AggressiveInlining = (System.Runtime.CompilerServices.MethodImplOptions)256;
    public const System.Runtime.CompilerServices.MethodImplOptions AggressiveOptimization = (System.Runtime.CompilerServices.MethodImplOptions)512;
  }
}

namespace FileSystem {
  internal static class MethodImplOptions {
    public const System.Runtime.CompilerServices.MethodImplOptions NoInlining = System.Runtime.CompilerServices.MethodImplOptions.NoInlining;
    public const System.Runtime.CompilerServices.MethodImplOptions NoOptimization = System.Runtime.CompilerServices.MethodImplOptions.NoOptimization;
    public const System.Runtime.CompilerServices.MethodImplOptions AggressiveInlining = (System.Runtime.CompilerServices.MethodImplOptions)256;
    public const System.Runtime.CompilerServices.MethodImplOptions AggressiveOptimization = (System.Runtime.CompilerServices.MethodImplOptions)512;
  }
}
