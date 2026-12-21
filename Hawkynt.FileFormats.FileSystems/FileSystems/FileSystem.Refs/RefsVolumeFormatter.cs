using System.Buffers.Binary;
using System.Text;

namespace FileSystem.Refs;

/// <summary>What a new ReFS volume is made with.</summary>
/// <param name="Bytes">The target's size: from <see cref="RefsVolumeFormatter.Geometry"/> up to one 64 MiB container more (the rest stays unused).</param>
/// <param name="Label">The volume label (up to 32 UTF-16 code units).</param>
/// <param name="Created">The format time; now when null.</param>
/// <param name="Seed">Seeds the volume's identifiers (signature, GUIDs, serial); random when null.</param>
/// <param name="IntegrityStreams">Integrity streams on for the root directory, so new files and directories inherit them (Format-Volume -SetIntegrityStreams $true).</param>
/// <param name="ClusterSize">4096 or 65536 bytes (Format-Volume -AllocationUnitSize).</param>
public sealed record RefsFormatOptions(long Bytes, string Label = "", DateTime? Created = null, int? Seed = null, bool IntegrityStreams = false, int ClusterSize = 4096);

/// <summary>
/// Creates an empty ReFS 3.7 volume with 4 KiB clusters, laid out as Windows Server 2022 lays out
/// a freshly formatted volume of the same size (measured on volumes it formatted, then mounted
/// read-write and dismounted): the boot sector and its copy, three superblocks, two checkpoints,
/// the metadata log, and every system table — object table, allocators, container table, schema
/// table, upcase table, logfile information, volume information, security descriptors, the
/// metadata directory, the root directory and System Volume Information — each built from its
/// rows, with every page checksum, checkpoint and superblock checksum computed. The volume's
/// identifiers (signature, GUIDs, serial number) and its timestamps are its own.
/// </summary>
/// <remarks>
/// Made: ReFS 3.7, 4096-byte clusters, 15 containers (<see cref="Geometry"/> bytes), layout in docs/REFS-FRESH-VOLUME-ON-DISK.md.
/// Everything else is refused before a byte is written.
/// </remarks>
public static class RefsVolumeFormatter {
  private const uint IntegrityAttribute = 0x8000;
  private const long ContainerBytes = 64L * 1024 * 1024;

  /// <summary>The volume Windows makes on a 1 GiB disk: 15 containers of 64 MiB (960 MiB), at either cluster size.</summary>
  public const long Geometry = 15 * ContainerBytes;

  /// <summary>
  /// The volume sizes made (each in a target of up to one container more): 15, 31 and 63
  /// containers, as Windows Server 2022 lays them out on 1, 2 and 4 GiB disks (4 KiB clusters;
  /// 64 KiB clusters on the 1 GiB layout only).
  /// </summary>
  public static IReadOnlyList<long> Geometries { get; } = [15 * ContainerBytes, 31 * ContainerBytes, 63 * ContainerBytes];

  /// <summary>
  /// What differs between the volumes Windows Server 2022 formats (measured on each): the page size
  /// (16 KiB = 4 clusters of 4 KiB, or 1 cluster of 64 KiB) and every cluster number with it; the
  /// containers' order on disk, which differs by volume size (container 4 always last); where the
  /// checkpoints sit; the upcase rows (341 or 5 461 bytes, so 10 or 3 leaves per copy); the schema
  /// table (a root over one leaf, or the root holding its rows); the container rows (0xA0 or 0xE0
  /// bytes); the allocators' table headers; the checkpoint's and superblock's own checksum (CRC32C
  /// or CRC64); and the change number the log, the checkpoint and the root and System Volume
  /// Information rows carry. Pages are given where they sit on the 1 GiB layout and land at the
  /// same offset in the same container on the others.
  /// </summary>
  private sealed record Profile(
    int ClusterSize, int PageSize, ulong ClustersPerContainer, int ContainerShift, ulong[] ContainerOrder,
    ulong[] CheckpointLcns, int LogControlClusters, bool LongSelfChecksum, ulong ChangeNumber,
    int UpcaseRowBytes, int[] UpcaseLeafRows, (ulong Table, ulong Physical)[] UpcaseLeaves,
    bool SchemaInLeaf, int SchemaNodeEnd, int ContainerRowBytes, ulong ContainerTableField80,
    ulong ContainerAllocatorTotal, (int Offset, ulong Value)[] MediumHeader, bool SystemFilesWord2,
    Dictionary<string, ulong> Pages) {
    public int PageClusters => this.PageSize / this.ClusterSize;
    public ulong Containers => (ulong)this.ContainerOrder.Length;
    public ulong TotalClusters => this.Containers * this.ClustersPerContainer;
    public long Bytes => (long)this.TotalClusters * this.ClusterSize;
    public ulong StartOf(ulong container) => (ulong)Array.IndexOf(this.ContainerOrder, container) * this.ClustersPerContainer;
    /// <summary>The log's data: containers 6 to 9, consecutive on every layout measured.</summary>
    public ulong LogDataStart => this.StartOf(6);
    public ulong LogDataEnd => this.StartOf(9) + this.ClustersPerContainer;
    /// <summary>The log's two control blocks open container 0xA.</summary>
    public ulong[] LogControlLcns => [this.StartOf(0xA), this.StartOf(0xA) + 1];
    /// <summary>Clusters of the boot tables the Small Allocator holds (three pages from 0x24).</summary>
    public ulong BootTablesClusters => 3UL * (ulong)this.PageClusters;
    /// <summary>A page given on the 1 GiB layout, at the same offset in the same container here.</summary>
    public ulong Place(ulong onSmallest) {
      var container = Order15[onSmallest / this.ClustersPerContainer];
      return this.StartOf(container) + onSmallest % this.ClustersPerContainer;
    }
  }

  /// <summary>The containers in their order on disk, 15 containers (1 GiB disk): container 4 sits last.</summary>
  private static readonly ulong[] Order15 = [2, 3, 5, 6, 7, 8, 9, 0xA, 0xB, 0xC, 0xD, 0xE, 0xF, 0x10, 4];

  /// <summary>31 containers (2 GiB disk) and 63 (4 GiB disk): the first containers' order differs, the data containers follow.</summary>
  private static readonly ulong[] Order31 = [2, 5, 0xA, 3, 6, 7, 8, 9, 0xB, 0xC, 0xD, .. DataContainers(31), 4];
  private static readonly ulong[] Order63 = [2, 5, 6, 7, 8, 9, 0xA, 3, 0xB, 0xC, 0xD, .. DataContainers(63), 4];

  private static IEnumerable<ulong> DataContainers(int containers) {
    for (var c = 0xEUL; c < (ulong)containers + 2; ++c) yield return c;
  }

  /// <summary>A container's class: 1 for the boot, checkpoint, log-control and last containers, 0x4001 for the Small Allocator's and the log's, 0x4200 for the Container Allocator's, 0x2040 for container 0xD, 0x2000 for data.</summary>
  private static uint ClassOf(ulong container) => container switch {
    2 or 3 or 4 or 0xA => 0x0001,
    >= 5 and <= 9 => 0x4001,
    0xB or 0xC => 0x4200,
    0xD => 0x2040,
    _ => 0x2000,
  };

  private static readonly Profile Clusters4K = new(
    ClusterSize: 4096, PageSize: 16384, ClustersPerContainer: 0x4000, ContainerShift: 15, ContainerOrder: Order15,
    CheckpointLcns: [0x9BC, 0x7350], LogControlClusters: 4, LongSelfChecksum: false, ChangeNumber: 0x10000000E,
    UpcaseRowBytes: 341, UpcaseLeafRows: [44, 42, 42, 42, 42, 42, 42, 42, 42, 7],
    // The upcase leaves of the two copies interleave: copy, copy, primary, primary, then alternating.
    UpcaseLeaves: [
      (8, 0x1C024), (8, 0x1C028), (7, 0x1C02C), (7, 0x1C030), (8, 0x1C034), (7, 0x1C038), (8, 0x1C03C), (7, 0x1C040),
      (8, 0x1C044), (7, 0x1C048), (8, 0x1C04C), (7, 0x1C050), (8, 0x1C054), (7, 0x1C058), (8, 0x1C05C), (7, 0x1C060),
      (8, 0x1C064), (7, 0x1C068), (8, 0x1C06C), (7, 0x1C070),
    ],
    SchemaInLeaf: true, SchemaNodeEnd: 0xCA8, ContainerRowBytes: 0xA0, ContainerTableField80: 0x00007FFFFFFFFF00UL,
    ContainerAllocatorTotal: 0x8000,
    MediumHeader: [(0x98, 0x1C0E4), (0xA0, 0x10000), (0xA8, 0x500), (0xB8, 0x8000), (0xC0, 0x80000029), (0xC8, 0x0000000340000000), (0xD0, 0x1290000)],
    SystemFilesWord2: false,
    Pages: new() {
      ["small"] = 0x24, ["containers"] = 0x28, ["containers2"] = 0x2C, ["security"] = 0x30, ["volume"] = 0x34,
      ["system"] = 0x1A04, ["svi"] = 0x200C, ["parentChild"] = 0x2200, ["541"] = 0x2400, ["volume2"] = 0x2404,
      ["root"] = 0x2604, ["objects"] = 0x2A04, ["objects2"] = 0x3200, ["540"] = 0x3400, ["E"] = 0x1C004,
      ["schema"] = 0x1C014, ["schema2"] = 0x1C018, ["upcase2"] = 0x1C01C, ["upcase"] = 0x1C020, ["log2"] = 0x1C074,
      ["log"] = 0x1C078, ["D"] = 0x1C07C, ["schemaLeaf"] = 0x1C080, ["schemaLeaf2"] = 0x1C084, ["F"] = 0x20008,
      ["refcount"] = 0x2000C, ["containerAllocator"] = 0x23000, ["medium"] = 0x23800,
    });

  /// <summary>The 2 GiB disk's layout: 31 containers, its own checkpoints and Medium Allocator header words (0xC0, 0xC8, 0xD0).</summary>
  private static readonly Profile Clusters4K31 = Clusters4K with {
    ContainerOrder = Order31, CheckpointLcns = [0x13F8, 0xEE34], ChangeNumber = 0x10000000F,
    MediumHeader = [(0x98, 0x1C0E4), (0xA0, 0x10000), (0xA8, 0x500), (0xB8, 0x8000), (0xC0, 0x80000011), (0xC8, 0x0000000740000000), (0xD0, 0x1110000)],
  };

  /// <summary>The 4 GiB disk's layout: 63 containers.</summary>
  private static readonly Profile Clusters4K63 = Clusters4K with {
    ContainerOrder = Order63, CheckpointLcns = [0x2874, 0x1E3F4], ChangeNumber = 0x10000000F,
    MediumHeader = [(0x98, 0x1C0E4), (0xA0, 0x10000), (0xA8, 0x500), (0xB8, 0x8000), (0xC0, 0x80000011), (0xC8, 0x0000000F40000000), (0xD0, 0x1110000)],
  };

  private static readonly Profile Clusters64K = new(
    ClusterSize: 65536, PageSize: 65536, ClustersPerContainer: 0x400, ContainerShift: 11, ContainerOrder: Order15,
    CheckpointLcns: [0xBD, 0x752], LogControlClusters: 2, LongSelfChecksum: true, ChangeNumber: 0x10000000F,
    UpcaseRowBytes: 5461, UpcaseLeafRows: [13, 11, 3],
    UpcaseLeaves: [(8, 0x1C0A), (8, 0x1C0B), (7, 0x1C0C), (7, 0x1C0D), (8, 0x1C0E), (7, 0x1C0F)],
    SchemaInLeaf: false, SchemaNodeEnd: 0xD8A8, ContainerRowBytes: 0xE0, ContainerTableField80: 0x0007FFFFFFFFFF00UL,
    ContainerAllocatorTotal: 0x800,
    MediumHeader: [(0x98, 0x1C48), (0xA0, 0x1000), (0xA8, 0x50), (0xB8, 0x80000), (0xC0, 0x800000029), (0xC8, 0x0000003400000000), (0xD0, 0x1290000)],
    SystemFilesWord2: true,
    Pages: new() {
      ["small"] = 0x24, ["containers"] = 0x25, ["containers2"] = 0x26, ["security"] = 0x200, ["volume"] = 0x20B,
      ["system"] = 0x29, ["svi"] = 0x209, ["parentChild"] = 0x28, ["541"] = 0x204, ["volume2"] = 0x20C,
      ["root"] = 0x20A, ["objects"] = 0x201, ["objects2"] = 0x203, ["540"] = 0x2B, ["E"] = 0x1C02,
      ["schema"] = 0x1C06, ["schema2"] = 0x1C07, ["upcase2"] = 0x1C08, ["upcase"] = 0x1C09, ["log2"] = 0x1C10,
      ["log"] = 0x1C11, ["D"] = 0x1C12, ["F"] = 0x2002, ["refcount"] = 0x2003, ["containerAllocator"] = 0x2200,
      ["medium"] = 0x2001,
    });

  private static readonly Profile[] Profiles = [Clusters4K, Clusters4K31, Clusters4K63, Clusters64K];

  /// <summary>Writes a new, empty volume over <paramref name="target"/>; refuses (writing nothing) any other geometry.</summary>
  public static void Format(Stream target, RefsFormatOptions options) {
    ArgumentNullException.ThrowIfNull(target);
    ArgumentNullException.ThrowIfNull(options);
    if (!target.CanSeek || !target.CanWrite) throw new IOException("ReFS: the target must be seekable and writable.");
    if (options.ClusterSize is not (4096 or 65536))
      throw new NotSupportedException("ReFS: volumes are made with 4 KiB or 64 KiB clusters.");
    // The largest layout that fits; the rest of the target, under one container, stays unused as Windows leaves it.
    var profile = Profiles.Where(p => p.ClusterSize == options.ClusterSize && p.Bytes <= options.Bytes && options.Bytes < p.Bytes + ContainerBytes)
      .FirstOrDefault()
      ?? throw new NotSupportedException($"ReFS: volumes are made of {string.Join(", ", Profiles.Where(p => p.ClusterSize == options.ClusterSize).Select(static p => $"{p.Containers} containers ({p.Bytes} bytes)"))}, each in a target of up to one 64 MiB container more.");
    if (options.Label.Length > 32) throw new ArgumentException("ReFS: the label is longer than 32 characters.", nameof(options));
    // Windows Server 2022 and 2025 found the cluster checksums of files written to a 64 KiB
    // integrity volume made this way corrupt (run 50727614918); no such volume was measured.
    if (options.IntegrityStreams && profile.ClusterSize != 4096)
      throw new NotSupportedException("ReFS: integrity streams are made on 4 KiB clusters only.");

    var random = options.Seed is { } seed ? new Random(seed) : new Random();
    var identity = new Identity(random, options.Created ?? DateTime.UtcNow);
    var volume = new VolumeBuilder(identity, options.Label, options.IntegrityStreams, profile);
    volume.Build();
    // A target that held anything starts again from zeros.
    target.SetLength(0);
    target.SetLength(options.Bytes);
    volume.WriteTo(target);
    target.Flush();
  }

  /// <summary>The volume's own identifiers: page signature (every page header +0x0C), volume GUID, log GUID, serial and the format time.</summary>
  private sealed class Identity {
    public Identity(Random random, DateTime created) {
      this.VolumeGuid = new byte[16];
      random.NextBytes(this.VolumeGuid);
      // Every page, superblock, checkpoint and log block carries the XOR of the volume GUID's four
      // dwords (measured: 9BB8118C-E5DC-3E49-89B8-2F01000E4265 gives 0xA142D2F7).
      for (var i = 0; i < 16; i += 4) this.Signature ^= BinaryPrimitives.ReadUInt32LittleEndian(this.VolumeGuid.AsSpan(i));
      this.LogGuid = new byte[16];
      random.NextBytes(this.LogGuid);
      var serial = new byte[8];
      random.NextBytes(serial);
      this.Serial = BinaryPrimitives.ReadUInt64LittleEndian(serial);
      this.FileTime = (ulong)created.ToFileTimeUtc();
    }

    public uint Signature { get; }
    public byte[] VolumeGuid { get; }
    public byte[] LogGuid { get; }
    public ulong Serial { get; }
    public ulong FileTime { get; }
  }

  /// <summary>One row of an MSB+ node: key, value, row flags, and whether the key is stored as the value's first bytes.</summary>
  private sealed record Row(byte[] Key, byte[] Value, ushort Flags = 0, bool KeyInValue = false, uint Tag = 0xFFFF0000u);

  /// <summary>
  /// One table's page, as Windows lays it out: the page header (signature, clock at 0x10, a
  /// per-table count at 0x18, self addresses, table id at 0x48), the node offset at 0x50, for a
  /// root the table descriptor at 0x54 and its table header (measured per table), and the node.
  /// </summary>
  private sealed class Page {
    public required ulong Table { get; init; }
    public required ulong Physical { get; init; }
    public required bool Virtual { get; init; }
    public ulong Clock { get; init; } = 1;
    public ulong Field18 { get; init; }
    public required int NodeOffset { get; init; }
    /// <summary>The node's end in the page; 0 for the page's end.</summary>
    public int NodeEnd { get; init; }
    public uint NodeFlags { get; init; } = 0x200;
    /// <summary>Bytes 0x54 up to the node: the descriptor and table header; empty for a leaf below a root.</summary>
    public byte[] Header { get; init; } = [];
    public List<Row> Rows { get; } = [];
    public byte[] Bytes { get; set; } = [];
  }

  private sealed class VolumeBuilder(Identity identity, string label, bool integrity, Profile p) {
    private readonly Dictionary<ulong, Page> _pages = [];
    private readonly List<(long Offset, byte[] Bytes)> _writes = [];

    private ulong ToVirtual(ulong physical) {
      var position = physical / p.ClustersPerContainer;
      if (position >= p.Containers) throw new InvalidOperationException($"ReFS: cluster 0x{physical:X} lies in no container.");
      return (p.ContainerOrder[position] << p.ContainerShift) | (physical % p.ClustersPerContainer);
    }

    public void Build() {
      // Page placement measured on the 1 GiB layout, moved to the same container offsets on this one.
      var at = p.Pages.ToDictionary(static kv => kv.Key, kv => p.Place(kv.Value));
      var cpc = p.ClustersPerContainer;
      var smallAllocator = this.Add(SystemRoot(0x22, at["small"], virtualAddress: false, nodeFlags: 0x600, schema: 0xE010, kind: 0xE010,
        header: Fields((0x80, p.BootTablesClusters + cpc))));
      // The container table's header: one more than the containers (0x78), the cluster count per
      // container (0x88), and 0xF at 0xA0 on every layout measured.
      var containerTable = this.Add(SystemRoot(0xB, at["containers"], virtualAddress: false, nodeFlags: 0x200, schema: 0xE0C0,
        header: Fields((0x78, p.Containers + 1), (0x80, p.ContainerTableField80), (0x88, cpc), (0xA0, 0xFUL))));
      var containerTableCopy = this.Add(SystemRoot(0xC, at["containers2"], virtualAddress: false, nodeFlags: 0x200, schema: 0xE0C0,
        header: Fields((0x78, p.Containers + 1), (0x80, p.ContainerTableField80), (0x88, cpc), (0xA0, 0xFUL))));
      var security = this.Add(ObjectRoot(0x530, at["security"], clock: 0xB, field18: 0, schema: 0x140, nodeOffset: 0x138));
      var volumeInfo = this.Add(ObjectRoot(0x500, at["volume"], clock: 0xA, field18: 0, schema: 0x150, nodeOffset: 0x138));
      var systemDirectory = this.Add(DirectoryRoot(0x520, at["system"], clock: 0x8, nodeOffsetFlags: 0x0001));
      var svi = this.Add(DirectoryRoot(0x701, at["svi"], clock: 0xB, nodeOffsetFlags: 0));
      var parentChild = this.Add(SystemRoot(0x3, at["parentChild"], virtualAddress: true, nodeFlags: 0x200, schema: 0xE040, clock: 0xC));
      var empty541 = this.Add(ObjectRoot(0x541, at["541"], clock: 0x8, field18: 4, schema: 0x160, nodeOffset: 0x138));
      var volumeInfoCopy = this.Add(ObjectRoot(0x501, at["volume2"], clock: 0xA, field18: 0, schema: 0x150, nodeOffset: 0x138));
      // A directory whose new children get integrity streams has 1 in its table descriptor (0x66),
      // as the metadata directory has; Windows' integrity volume's root has it.
      var root = this.Add(DirectoryRoot(0x600, at["root"], clock: 0xB, nodeOffsetFlags: integrity ? (ushort)1 : (ushort)0));
      var objects = this.Add(SystemRoot(0x2, at["objects"], virtualAddress: true, nodeFlags: 0x200, schema: 0xE030, clock: 0xC,
        header: Fields((0x78, 1UL), (0x88, 0x701UL))));
      var objectsCopy = this.Add(SystemRoot(0x4, at["objects2"], virtualAddress: true, nodeFlags: 0x200, schema: 0xE030, clock: 0xC,
        header: Fields((0x78, 1UL), (0x88, 0x701UL))));
      var empty540 = this.Add(ObjectRoot(0x540, at["540"], clock: 0x8, field18: 4, schema: 0x160, nodeOffset: 0x138));
      var tableE = this.Add(SystemRoot(0xE, at["E"], virtualAddress: true, nodeFlags: 0x200, schema: 0xE100));
      // The schema table: on 16 KiB pages a root over one leaf, on 64 KiB pages the root holds the rows.
      var schemaRoot = this.Add(SchemaRoot(0x1, at["schema"], p.SchemaInLeaf, p.SchemaNodeEnd));
      var schemaRootCopy = this.Add(SchemaRoot(0x6, at["schema2"], p.SchemaInLeaf, p.SchemaNodeEnd));
      var upcaseCopy = this.Add(InnerRoot(0x8, at["upcase2"], schema: 0xE090, nodeOffset: 0xC0, nodeEnd: 0, clock: 0));
      var upcase = this.Add(InnerRoot(0x7, at["upcase"], schema: 0xE090, nodeOffset: 0xC0, nodeEnd: 0, clock: 0));
      var logInfoCopy = this.Add(LogRoot(0xA, at["log2"]));
      var logInfo = this.Add(LogRoot(0x9, at["log"]));
      var emptyD = this.Add(ObjectRoot(0xD, at["D"], clock: 0, field18: 4, schema: 0xE0D0, nodeOffset: 0x138, kind: 0));
      var schemaRows = p.SchemaInLeaf ? this.Add(Leaf(0x1, at["schemaLeaf"], clock: 1)) : schemaRoot;
      var schemaRowsCopy = p.SchemaInLeaf ? this.Add(Leaf(0x6, at["schemaLeaf2"], clock: 1)) : schemaRootCopy;
      var tableF = this.Add(SystemRoot(0xF, at["F"], virtualAddress: true, nodeFlags: 0x600, schema: 0xE080));
      var blockRefcount = this.Add(SystemRoot(0x5, at["refcount"], virtualAddress: true, nodeFlags: 0x600, schema: 0xE0B0));
      var containerAllocator = this.Add(SystemRoot(0x20, at["containerAllocator"], virtualAddress: true, nodeFlags: 0x600, schema: 0xE010, kind: 0xE010, clock: 0xD,
        header: Fields((0x80, p.ContainerAllocatorTotal))));
      var mediumAllocator = this.Add(SystemRoot(0x21, at["medium"], virtualAddress: true, nodeFlags: 0x600, schema: 0xE010, kind: 0xE010, clock: 0xD,
        header: Fields([(0x78, 2UL), (0x80, p.TotalClusters), .. p.MediumHeader.Select(static f => (f.Offset, f.Value))])));

      // Rows.
      foreach (var container in p.ContainerOrder.Order()) {
        var value = new byte[p.ContainerRowBytes];
        W64(value, 0, container);
        W32(value, 0x0C, 1);
        W32(value, 0x10, 1);
        W32(value, 0x14, ClassOf(container));
        W32(value, 0x18, (uint)cpc);
        value.AsSpan(0x20, 0x10).Fill(0xFF);
        W32(value, 0x4C, 1);
        // The container's first cluster and length close the row.
        W64(value, p.ContainerRowBytes - 0x10, p.StartOf(container));
        W64(value, p.ContainerRowBytes - 0x08, cpc);
        containerTable.Rows.Add(new Row(value[..0x10], value, KeyInValue: true));
        containerTableCopy.Rows.Add(new Row(value[..0x10], value.ToArray(), KeyInValue: true));
      }

      foreach (var (key, hex) in RefsFormatConstants.Schemas) {
        schemaRows.Rows.Add(new Row(U32Key(key), this.Schema(hex)));
        schemaRowsCopy.Rows.Add(new Row(U32Key(key), this.Schema(hex)));
      }

      foreach (var (key, hex) in RefsFormatConstants.SecurityDescriptors)
        security.Rows.Add(new Row(Convert.FromHexString(key), Convert.FromHexString(hex)));

      var labelBytes = Encoding.Unicode.GetBytes(label);
      foreach (var info in new[] { volumeInfo, volumeInfoCopy }) {
        foreach (var (flags, key, value) in RefsFormatConstants.VolumeInformation) {
          var bytes = BinaryPrimitives.ReadUInt64LittleEndian(Convert.FromHexString(key)) == 0x510 ? labelBytes : this.Times(value);
          info.Rows.Add(new Row(Convert.FromHexString(key), bytes, flags));
        }
      }
      foreach (var (flags, key, value) in RefsFormatConstants.SystemDirectory) {
        var bytes = this.Times(value);
        if (p.SystemFilesWord2 && key.StartsWith("30000100", StringComparison.Ordinal)) {
          // The system files' records on 64 KiB clusters carry 2 where 4 KiB ones carry 1 (the u16
          // at 0x16 of the record, and of the stream record at 0x178 that the security file has).
          if (R16(bytes, 0x16) == 1) W16(bytes, 0x16, 2);
          if (bytes.Length > 0x180 && R32(bytes, 0x178) == 0x1A0 && R16(bytes, 0x17C) == 2 && R16(bytes, 0x17E) == 1) W16(bytes, 0x17E, 2);
        }
        systemDirectory.Rows.Add(new Row(Convert.FromHexString(key), bytes, flags));
      }
      foreach (var (flags, key, value) in RefsFormatConstants.RootDirectory) {
        var bytes = this.Times(value);
        // With integrity streams the root directory's header carries the integrity attribute
        // (0x8000 at 0x48), measured on the volume Format-Volume -SetIntegrityStreams made.
        if (integrity && key == "10000000") W32(bytes, 0x48, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0x48)) | IntegrityAttribute);
        root.Rows.Add(new Row(Convert.FromHexString(key), bytes, flags));
      }
      foreach (var (flags, key, value) in RefsFormatConstants.SystemVolumeInformation)
        svi.Rows.Add(new Row(Convert.FromHexString(key), this.Times(value), flags));

      // The root directory's children in the parent-child table: the metadata directory and SVI.
      foreach (var child in new ulong[] { 0x520, 0x701 }) {
        var value = new byte[0x20];
        W64(value, 0x08, 0x600);
        W64(value, 0x18, child);
        parentChild.Rows.Add(new Row(value.ToArray(), value, KeyInValue: true));
      }

      // Table F: one range covering the volume.
      {
        var value = new byte[0x18];
        W64(value, 0x08, p.TotalClusters);
        // The range's length again, as a u16 that saturates (0xFFFF for 0x3C000 clusters, 0x3C00 for 0x3C00).
        W16(value, 0x10, (ushort)Math.Min(p.TotalClusters, 0xFFFF));
        W16(value, 0x12, 2);
        W32(value, 0x14, 0x00000100);
        tableF.Rows.Add(new Row(value[..0x10], value, KeyInValue: true));
      }

      // Logfile information: name and the log's place.
      foreach (var info in new[] { logInfo, logInfoCopy }) {
        info.Rows.Add(new Row(U32Key(0), Encoding.ASCII.GetBytes("Logfile Information Table")));
        var value = new byte[0x30];
        W64(value, 0x00, p.LogDataStart);
        W64(value, 0x08, p.LogDataEnd);
        W64(value, 0x10, p.LogDataEnd - p.LogDataStart);
        W64(value, 0x18, p.LogControlLcns[0]);
        W64(value, 0x20, p.LogControlLcns[1]);
        info.Rows.Add(new Row(U32Key(1), value));
      }

      // The upcase table: a name row, the entry count, then the 64 Ki code units in rows.
      var upcaseRows = UpcaseRows(p.UpcaseRowBytes);
      foreach (var (table, rootPage) in new[] { (8UL, upcaseCopy), (7UL, upcase) }) {
        var placements = p.UpcaseLeaves.Where(l => l.Table == table).Select(l => p.Place(l.Physical)).ToList();
        var taken = 0;
        for (var i = 0; i < placements.Count; ++i) {
          var leaf = this.Add(Leaf(table, placements[i], clock: 0));
          leaf.Rows.AddRange(upcaseRows.Skip(taken).Take(p.UpcaseLeafRows[i]));
          taken += p.UpcaseLeafRows[i];
        }
      }

      // Object table rows reference every object table; their page references are filled in
      // once the pages are built. The root's and System Volume Information's rows carry one more
      // logged change with integrity streams and on 64 KiB clusters.
      var directoryChange = integrity ? 0x10000000FUL : p.ChangeNumber;
      this._objectPages = new (ulong Oid, Page Page, ulong Trailer, ulong Lsn)[] {
        (0x7, upcase, 0, 0), (0x8, upcaseCopy, 0, 0), (0x9, logInfo, 0, 0), (0xA, logInfoCopy, 0, 0), (0xD, emptyD, 0, 0x1),
        (0x500, volumeInfo, 0, 0x10000000E), (0x501, volumeInfoCopy, 0, 0x10000000E), (0x520, systemDirectory, 0x500, 0x10000000A),
        (0x530, security, 0, 0x10000000E), (0x540, empty540, 0, 0x10000000A), (0x541, empty541, 0, 0x10000000A),
        (0x600, root, 1, directoryChange), (0x701, svi, 1, directoryChange),
      };
      this._objects = objects;
      this._objectsCopy = objectsCopy;
      this._roots = [
        objects, mediumAllocator, containerAllocator, schemaRoot, parentChild, objectsCopy, blockRefcount,
        containerTable, containerTableCopy, schemaRootCopy, tableE, tableF, smallAllocator,
      ];
      this._allocators = (smallAllocator, containerAllocator, mediumAllocator);
      this._innerChildren = [];
      if (p.SchemaInLeaf) {
        this._innerChildren[schemaRoot] = [([], schemaRows)];
        this._innerChildren[schemaRootCopy] = [([], schemaRowsCopy)];
      }
      foreach (var (table, rootPage) in new[] { (8UL, upcaseCopy), (7UL, upcase) }) {
        var children = new List<(byte[], Page)>();
        var leaves = p.UpcaseLeaves.Where(l => l.Table == table).Select(l => this._pages[p.Place(l.Physical)]).ToList();
        for (var i = 0; i < leaves.Count; ++i)
          children.Add((i == leaves.Count - 1 ? [] : leaves[i].Rows[^1].Key, leaves[i]));
        this._innerChildren[rootPage] = children;
      }
    }

    /// <summary>
    /// A schema row for this page size: the fields that hold the page size (0x3C, 0x4000 on 16 KiB
    /// pages) and a quarter of it (0x40, 0x1000), and the schema table's own row's node size (0x30,
    /// the root node's end + 0xF0), measured on both volumes.
    /// </summary>
    private byte[] Schema(string hex) {
      var value = Convert.FromHexString(hex);
      if (p.PageSize == 16384) return value;
      if (value.Length >= 0x40 && R32(value, 0x3C) == 0x4000) W32(value, 0x3C, (uint)p.PageSize);
      if (value.Length >= 0x44 && R32(value, 0x40) == 0x1000) W32(value, 0x40, (uint)(p.PageSize / 4));
      if (value.Length >= 0x34 && R32(value, 0x30) == 0xCA8 + 0xF0) W32(value, 0x30, (uint)(p.SchemaNodeEnd + 0xF0));
      return value;
    }

    private (ulong Oid, Page Page, ulong Trailer, ulong Lsn)[] _objectPages = [];
    private Page _objects = null!;
    private Page _objectsCopy = null!;
    private Page[] _roots = [];
    private (Page Small, Page Container, Page Medium) _allocators;
    private Dictionary<Page, List<(byte[] Separator, Page Child)>> _innerChildren = [];

    private byte[] Times(string hex) => Convert.FromHexString(hex.Replace("{T}", Convert.ToHexString(BitConverter.GetBytes(identity.FileTime))));

    private Page Add(Page page) {
      this._pages.Add(page.Physical, page);
      return page;
    }

    public void WriteTo(Stream target) {
      // Allocators first: their rows depend on which clusters every structure takes.
      this.FillAllocators();
      // Pages bottom-up: leaves, inner roots referencing them, object tables, then the rest.
      foreach (var page in this._pages.Values.Where(p => p.NodeFlags == 0)) this.Pack(page);
      foreach (var (rootPage, children) in this._innerChildren) {
        foreach (var (separator, child) in children)
          rootPage.Rows.Add(new Row(separator, this.Reference(child), Flags: (ushort)(separator.Length == 0 ? 2 : 0), KeyInValue: separator.Length == 0));
        this.Pack(rootPage);
      }
      foreach (var page in this._pages.Values.Where(p => p.Bytes.Length == 0 && p != this._objects && p != this._objectsCopy)) this.Pack(page);
      foreach (var table in new[] { this._objects, this._objectsCopy }) {
        foreach (var (oid, page, trailer, lsn) in this._objectPages) {
          var key = new byte[16];
          W64(key, 8, oid);
          var value = new byte[trailer == 0 ? 0xF0 : 0xF8];
          W64(value, 0x00, 2);
          W32(value, 0x08, 0x18);
          W32(value, 0x0C, 0x30);
          W32(value, 0x10, 0xC8);
          W32(value, 0x14, trailer == 0 ? 0u : 8u);
          W64(value, 0x18, lsn);
          this.Reference(page).CopyTo(value, 0x20);
          if (trailer != 0) W64(value, 0xC8, trailer);
          table.Rows.Add(new Row(key, value));
        }
        this.Pack(table);
      }

      foreach (var page in this._pages.Values) this.Place(page);
      this.WriteLog();
      this.WriteCheckpoints();
      this.WriteSuperblocks();
      this.WriteBoot();
      target.Position = 0;
      foreach (var (offset, bytes) in this._writes) {
        target.Position = offset;
        target.Write(bytes);
      }
    }

    /// <summary>A page reference to <paramref name="page"/>: its addresses (one per cluster of the page), CRC64 descriptor and digest (0x30 bytes).</summary>
    private byte[] Reference(Page page) {
      var reference = new byte[0x30];
      for (var i = 0; i < p.PageClusters; ++i) {
        var physical = page.Physical + (ulong)i;
        W64(reference, i * 8, page.Virtual ? this.ToVirtual(physical) : physical);
      }
      reference[0x22] = 2;
      reference[0x23] = 8;
      W32(reference, 0x24, 8);
      RefsChecksum.RefreshPageReference(reference, page.Bytes);
      return reference;
    }

    private void Pack(Page page) {
      var bytes = new byte[p.PageSize];
      "MSB+"u8.CopyTo(bytes);
      W32(bytes, 0x04, 2);
      W32(bytes, 0x0C, identity.Signature);
      W64(bytes, 0x10, page.Clock);
      W64(bytes, 0x18, page.Field18);
      for (var i = 0; i < p.PageClusters; ++i) {
        var physical = page.Physical + (ulong)i;
        W64(bytes, 0x20 + i * 8, page.Virtual ? this.ToVirtual(physical) : physical);
      }
      W64(bytes, 0x48, page.Table);
      W32(bytes, 0x50, (uint)(page.NodeOffset - 0x50));
      page.Header.CopyTo(bytes, 0x54);
      var node = page.NodeOffset;
      var indexEnd = (page.NodeEnd == 0 ? p.PageSize : page.NodeEnd) - node;
      var cursor = 0x28;
      var index = new List<uint>();
      foreach (var row in page.Rows) {
        var serialized = Serialize(row);
        serialized.CopyTo(bytes, node + cursor);
        index.Add(row.Tag | (uint)cursor);
        cursor += serialized.Length;
      }
      var indexStart = indexEnd - index.Count * 4;
      if (cursor > indexStart) throw new InvalidOperationException($"ReFS: table 0x{page.Table:X} does not fit its page.");
      for (var i = 0; i < index.Count; ++i) W32(bytes, node + indexStart + i * 4, index[i]);
      W32(bytes, node + 0x00, 0x28);
      W32(bytes, node + 0x04, (uint)cursor);
      W32(bytes, node + 0x08, (uint)(indexStart - cursor));
      W32(bytes, node + 0x0C, page.NodeFlags);
      W32(bytes, node + 0x10, (uint)indexStart);
      W32(bytes, node + 0x14, (uint)index.Count);
      W32(bytes, node + 0x20, (uint)indexEnd);
      if (page.Header.Length >= 0x24) {
        // The descriptor's leaf-page and row counts.
        var leaves = this._innerChildren.TryGetValue(page, out var children) ? (ulong)children.Count : 0;
        var rows = this._innerChildren.TryGetValue(page, out children) ? (ulong)children.Sum(c => c.Child.Rows.Count) : (ulong)page.Rows.Count;
        W64(bytes, 0x68, leaves);
        W64(bytes, 0x70, rows);
      }
      page.Bytes = bytes;
    }

    private static byte[] Serialize(Row row) {
      var keyOffset = 0x10;
      var valueOffset = row.KeyInValue ? keyOffset : Align8(keyOffset + row.Key.Length);
      var size = Align8(valueOffset + row.Value.Length);
      var bytes = new byte[size];
      W32(bytes, 0, (uint)size);
      W16(bytes, 4, (ushort)keyOffset);
      W16(bytes, 6, (ushort)row.Key.Length);
      W16(bytes, 8, row.Flags);
      W16(bytes, 10, (ushort)valueOffset);
      W16(bytes, 12, (ushort)row.Value.Length);
      if (!row.KeyInValue) row.Key.CopyTo(bytes, keyOffset);
      row.Value.CopyTo(bytes, valueOffset);
      return bytes;
    }

    private void Place(Page page) => this._writes.Add(((long)page.Physical * p.ClusterSize, page.Bytes));

    /// <summary>Clusters every structure takes, by physical LCN.</summary>
    private HashSet<ulong> Used() {
      var used = new HashSet<ulong>();
      void Range(ulong start, ulong count) { for (var i = 0UL; i < count; ++i) used.Add(start + i); }
      Range(0, 0x24);                    // the boot area: boot sector, superblock and the clusters up to the first table
      Range(p.TotalClusters - 4, 4);     // the superblock copies and the boot sector copy at the volume's end
      foreach (var lcn in p.CheckpointLcns) Range(lcn, (ulong)p.PageClusters);
      Range(p.LogDataStart, p.LogDataEnd - p.LogDataStart);
      Range(p.LogControlLcns[0], (ulong)p.LogControlClusters); // the log's control area
      foreach (var page in this._pages.Values) Range(page.Physical, (ulong)p.PageClusters);
      return used;
    }

    private void FillAllocators() {
      var used = this.Used();
      var (small, container, medium) = this._allocators;
      var cpc = p.ClustersPerContainer;
      // The Medium Allocator: the whole volume, one row per container in disk order, measured on
      // every layout: a bitmap row for containers 2, 3, 0xA and 4 (flags 5 for container 0xD), an
      // allocated compact row for the Small Allocator's container 5 and the Container Allocator's
      // 0xB and 0xC, one allocated compact row over the log's containers 6..9, and one free compact
      // row over the data containers. A bitmap row's last word is its allocated count.
      Row? first = null;
      for (var position = 0; position < p.ContainerOrder.Length;) {
        var id = p.ContainerOrder[position];
        var start = (ulong)position * cpc;
        if (id is >= 6 and <= 9 or >= 0xE) {
          // A run of log containers, or of data containers, is one compact row.
          var log = id is >= 6 and <= 9;
          var end = position;
          while (end < p.ContainerOrder.Length && (p.ContainerOrder[end] is >= 6 and <= 9) == log && (log || p.ContainerOrder[end] >= 0xE)) ++end;
          medium.Rows.Add(CompactRow(start, (ulong)(end - position) * cpc, allocated: log));
          position = end;
          continue;
        }
        var row = id switch {
          5 or 0xB or 0xC => CompactRow(start, cpc, allocated: true),
          0xD => this.BitmapRow(used, start, cpc, 0x218, shortBitmap: false, bitmapFlags: 0x0005),
          _ => this.BitmapRow(used, start, cpc, 0x218, shortBitmap: false),
        };
        first ??= row;
        medium.Rows.Add(row);
        ++position;
      }
      // The Small Allocator: the boot tables (three pages from 0x24) and container 5's band, physically addressed.
      small.Rows.Add(this.BitmapRow(used, 0x24, p.BootTablesClusters, 0x118, shortBitmap: true, tail: 0));
      small.Rows.Add(this.BitmapRow(used, p.StartOf(5), cpc, 0x118, shortBitmap: false, tail: 0));
      // The Container Allocator: containers 0xB and 0xC, holding the allocator and refcount pages;
      // its first row's last word repeats the Medium Allocator's first row's allocated count.
      container.Rows.Add(this.BitmapRow(used, p.StartOf(0xB), cpc, 0x118, shortBitmap: false, tail: R16(first!.Value, 0x16)));
      container.Rows.Add(this.BitmapRow(used, p.StartOf(0xC), cpc, 0x118, shortBitmap: false, tail: 0));
      // Free counts in the allocator headers (u64 at 0x88).
      foreach (var allocator in new[] { small, container, medium })
        W64(allocator.Header, 0x88 - 0x54, allocator.Rows.Aggregate(0UL, (sum, r) => sum + FreeOf(r.Value)));
    }

    /// <summary>A row's free clusters: a bitmap row's count; a compact row's whole length when free (+0x16 zero), none when allocated.</summary>
    private static ulong FreeOf(byte[] value) {
      var length = BinaryPrimitives.ReadUInt64LittleEndian(value.AsSpan(8));
      return R16(value, 0x12) == 2
        ? (R16(value, 0x16) == 0 ? length : 0)
        : R16(value, 0x10);
    }

    /// <summary>
    /// A bitmap row [start, length]: free count (+0x10), flags 1 (or <paramref name="bitmapFlags"/>),
    /// a measured header word, a last word (the allocated count unless given), then one bit per cluster.
    /// </summary>
    private Row BitmapRow(HashSet<ulong> used, ulong start, ulong length, ushort headerWord, bool shortBitmap, ushort bitmapFlags = 0x0001, int tail = -1) {
      var bitmapBytes = shortBitmap ? Align8((int)((length + 7) / 8)) : (int)(p.ClustersPerContainer / 8);
      var value = new byte[0x18 + bitmapBytes];
      W64(value, 0, start);
      W64(value, 8, length);
      var allocated = 0;
      for (var i = 0UL; i < length; ++i) {
        if (!used.Contains(start + i)) continue;
        value[0x18 + (int)(i >> 3)] |= (byte)(1 << (int)(i & 7));
        ++allocated;
      }
      // A short bitmap's bits past the row's length, up to the next byte, are set, as Windows writes them.
      if (shortBitmap)
        for (var i = length; i < (length + 7) / 8 * 8; ++i)
          value[0x18 + (int)(i >> 3)] |= (byte)(1 << (int)(i & 7));
      W16(value, 0x10, (ushort)(length - (ulong)allocated));
      W16(value, 0x12, allocated == 0 && bitmapFlags == 0x0005 ? (ushort)0x0005 : (ushort)0x0001);
      W16(value, 0x14, headerWord);
      W16(value, 0x16, (ushort)(tail >= 0 ? tail : allocated));
      return new Row(value[..0x10], value, KeyInValue: true);
    }

    private static Row CompactRow(ulong start, ulong length, bool allocated) {
      var value = new byte[0x18];
      W64(value, 0, start);
      W64(value, 8, length);
      // The free count saturates (0xFFFF for the 0x4C000 free clusters of the 2 GiB layout).
      W16(value, 0x10, allocated ? (ushort)0 : (ushort)Math.Min(length, 0xFFFF));
      W16(value, 0x12, 2);
      W16(value, 0x14, 0x200);
      W16(value, 0x16, allocated ? (ushort)0xFFFF : (ushort)0);
      return new Row(value[..0x10], value, KeyInValue: true);
    }

    /// <summary>The two log control blocks: 4 KiB each, at the start of their cluster; the log's area in 4 KiB blocks.</summary>
    private void WriteLog() {
      var blocksPerCluster = (ulong)(p.ClusterSize / 4096);
      for (var i = 0; i < p.LogControlLcns.Length; ++i) {
        var block = new byte[4096];
        "MLog"u8.CopyTo(block);
        W32(block, 0x04, identity.Signature);
        W32(block, 0x08, 1);
        W32(block, 0x0C, 0x1000);
        identity.LogGuid.CopyTo(block, 0x10);
        W64(block, 0x20, 2);
        W32(block, 0x38, 1);
        W32(block, 0x3C, 1);
        W32(block, 0x54, 0x78);
        W64(block, 0x98, 0xE48);
        W64(block, 0xA0, 0x38);
        W64(block, 0xA8, 1);
        W64(block, 0xB0, i == 0 ? 0x11UL : 0x10UL);
        W64(block, 0xB8, p.LogDataStart * blocksPerCluster);
        W64(block, 0xC0, p.LogDataEnd * blocksPerCluster);
        W64(block, 0xC8, p.ChangeNumber);
        W64(block, 0xD0, p.ChangeNumber);
        identity.LogGuid.CopyTo(block, 0xD8);
        W32(block, 0xE8, 2);
        W32(block, 0xEC, 1);
        W32(block, 0xF0, 1);
        W32(block, 0xF4, i == 0 ? 0xEu : 0xDu);
        W64(block, 0x80, FoldQwords(block));
        this._writes.Add(((long)p.LogControlLcns[i] * p.ClusterSize, block));
      }
    }

    /// <summary>A control block's checksum: the XOR of all its dwords with the checksum field zero (measured on Windows' control blocks).</summary>
    private static ulong FoldQwords(byte[] block) {
      uint result = 0;
      for (var i = 0; i < block.Length; i += 4) result ^= BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(i));
      return result;
    }

    /// <summary>The self-checksum descriptor at 0xD0 of a checkpoint or superblock: the block's own LCN, then CRC32C (4 bytes) or, on 64 KiB clusters, CRC64 (8 bytes).</summary>
    private void SelfChecksum(byte[] bytes, ulong lcn) {
      W64(bytes, 0xD0, lcn);
      bytes[0xF2] = p.LongSelfChecksum ? (byte)2 : (byte)1;
      bytes[0xF3] = 8;
      W32(bytes, 0xF4, p.LongSelfChecksum ? 8u : 4u);
      RefsChecksum.RefreshSelfChecksum(bytes, p.ClusterSize, 0xD0, 0x68);
    }

    private void WriteCheckpoints() {
      for (var c = 0; c < p.CheckpointLcns.Length; ++c) {
        var bytes = new byte[p.PageSize];
        "CHKP"u8.CopyTo(bytes);
        W32(bytes, 0x04, 2);
        W32(bytes, 0x0C, identity.Signature);
        var clock = c == 0 ? 0xEUL : 0xFUL;
        W64(bytes, 0x10, clock);
        W64(bytes, 0x20, p.CheckpointLcns[c]);
        W16(bytes, 0x54, 3);
        W16(bytes, 0x56, 7);
        W32(bytes, 0x58, 0xD0);
        W32(bytes, 0x5C, 0x68);
        W64(bytes, 0x60, clock);
        W64(bytes, 0x68, c == 0 ? 0xAUL : 0xBUL);
        W64(bytes, 0x70, p.ChangeNumber);
        W32(bytes, 0x78, 2);
        W32(bytes, 0x88, 0x680);
        W32(bytes, 0x8C, 0x20);
        W32(bytes, 0x90, (uint)this._roots.Length);
        for (var r = 0; r < this._roots.Length; ++r) {
          var offset = 0x138 + r * 0x68;
          W32(bytes, 0x94 + r * 4, (uint)offset);
          this.Reference(this._roots[r]).CopyTo(bytes, offset);
        }
        this.SelfChecksum(bytes, p.CheckpointLcns[c]);
        this._writes.Add(((long)p.CheckpointLcns[c] * p.ClusterSize, bytes));
      }
    }

    private void WriteSuperblocks() {
      foreach (var lcn in new[] { 0x1EUL, p.TotalClusters - 3, p.TotalClusters - 2 }) {
        var bytes = new byte[p.ClusterSize];
        "SUPB"u8.CopyTo(bytes);
        W32(bytes, 0x04, 2);
        W32(bytes, 0x0C, identity.Signature);
        W64(bytes, 0x20, lcn);
        identity.VolumeGuid.CopyTo(bytes, 0x50);
        W64(bytes, 0x68, 1);
        W32(bytes, 0x70, 0xC0);
        W32(bytes, 0x74, 2);
        W32(bytes, 0x78, 0xD0);
        W32(bytes, 0x7C, 0x68);
        W64(bytes, 0xC0, p.CheckpointLcns[0]);
        W64(bytes, 0xC8, p.CheckpointLcns[1]);
        this.SelfChecksum(bytes, lcn);
        this._writes.Add(((long)lcn * p.ClusterSize, bytes));
      }
    }

    private void WriteBoot() {
      var vbr = new byte[512];
      "ReFS"u8.CopyTo(vbr.AsSpan(3));
      "FSRS"u8.CopyTo(vbr.AsSpan(0x10));
      W16(vbr, 0x14, 0x200);
      W64(vbr, 0x18, (ulong)(p.Bytes / 512));
      W32(vbr, 0x20, 512);
      W32(vbr, 0x24, (uint)(p.ClusterSize / 512));
      vbr[0x28] = 3;
      vbr[0x29] = 7;
      W32(vbr, 0x2C, 0x26);
      W64(vbr, 0x38, identity.Serial);
      W64(vbr, 0x40, p.ClustersPerContainer * (ulong)p.ClusterSize);
      W16(vbr, 0x16, RefsVolumeHeader.ComputeVbrChecksum(vbr));
      this._writes.Add((0, vbr));
      this._writes.Add((p.Bytes - 512, vbr));
    }
  }

  // Page kinds.

  private static Page SystemRoot(ulong table, ulong physical, bool virtualAddress, uint nodeFlags, uint schema, ushort kind = 0, ulong clock = 1, byte[]? header = null)
    => new() {
      Table = table, Physical = physical, Virtual = virtualAddress, Clock = clock, NodeOffset = 0x278, NodeFlags = nodeFlags,
      Header = Descriptor(0x278, kind, schema, header ?? [], extra: 0),
    };

  private static Page ObjectRoot(ulong table, ulong physical, ulong clock, ulong field18, uint schema, int nodeOffset, ushort kind = 1)
    => new() {
      Table = table, Physical = physical, Virtual = true, Clock = clock, Field18 = field18, NodeOffset = nodeOffset,
      Header = Descriptor(nodeOffset, kind, schema, [], extra: 0),
    };

  private static Page DirectoryRoot(ulong table, ulong physical, ulong clock, ushort nodeOffsetFlags)
    => new() {
      Table = table, Physical = physical, Virtual = true, Clock = clock, Field18 = 6, NodeOffset = 0xB8,
      Header = Descriptor(0xB8, 1, 0x130, [], extra: nodeOffsetFlags),
    };

  private static Page InnerRoot(ulong table, ulong physical, uint schema, int nodeOffset, int nodeEnd, ulong clock = 1)
    => new() {
      Table = table, Physical = physical, Virtual = true, Clock = clock, NodeOffset = nodeOffset, NodeEnd = nodeEnd, NodeFlags = 0x301,
      Header = Descriptor(nodeOffset, 0, schema, [], extra: 0),
    };

  /// <summary>The schema table's root: over one leaf (16 KiB pages), or holding the rows itself (64 KiB pages); its node ends <paramref name="nodeEnd"/> past 0x140.</summary>
  private static Page SchemaRoot(ulong table, ulong physical, bool overLeaf, int nodeEnd)
    => new() {
      Table = table, Physical = physical, Virtual = true, Clock = 1, NodeOffset = 0x140, NodeEnd = 0x140 + nodeEnd, NodeFlags = overLeaf ? 0x301u : 0x200u,
      Header = Descriptor(0x140, 0, 0xE060, [], extra: 0),
    };

  private static Page LogRoot(ulong table, ulong physical)
    => new() {
      Table = table, Physical = physical, Virtual = true, Clock = 0, Field18 = 2, NodeOffset = 0xC0,
      Header = Descriptor(0xC0, 0, 0xE090, [], extra: 0),
    };

  private static Page Leaf(ulong table, ulong physical, ulong clock)
    => new() { Table = table, Physical = physical, Virtual = true, Clock = clock, NodeOffset = 0x58, NodeFlags = 0, Header = new byte[4] };

  /// <summary>
  /// The table descriptor at 0x54 — [u16 0x28, u16 kind, u32 1, u32 schema, u32 schema, u16 2,
  /// u16 extra, …, leaf-page count u64 at 0x68, row count u64 at 0x70] — and the table header
  /// that follows it up to the node, given as (page offset, u64) fields.
  /// </summary>
  private static byte[] Descriptor(int nodeOffset, ushort kind, uint schema, byte[] header, ushort extra) {
    var bytes = new byte[nodeOffset - 0x54];
    W16(bytes, 0x00, 0x28);
    W16(bytes, 0x02, kind);
    W32(bytes, 0x04, 1);
    W32(bytes, 0x08, schema);
    W32(bytes, 0x0C, schema);
    W16(bytes, 0x10, 2);
    W16(bytes, 0x12, extra);
    header.CopyTo(bytes, 0);
    if (header.Length > 0) {
      // Header fields are page offsets ≥ 0x78; restore the descriptor the copy overwrote.
      W16(bytes, 0x00, 0x28);
      W16(bytes, 0x02, kind);
      W32(bytes, 0x04, 1);
      W32(bytes, 0x08, schema);
      W32(bytes, 0x0C, schema);
      W16(bytes, 0x10, 2);
      W16(bytes, 0x12, extra);
    }
    return bytes;
  }

  /// <summary>Table-header fields as a byte image relative to 0x54 (offsets given as page offsets).</summary>
  private static byte[] Fields(params (int PageOffset, ulong Value)[] fields) {
    var bytes = new byte[0x224];
    foreach (var (offset, value) in fields) W64(bytes, offset - 0x54, value);
    return bytes;
  }

  /// <summary>The upcase table rows: name, entry count, then the 0x10000 two-byte entries in rows of <paramref name="rowBytes"/> bytes (341 on 16 KiB pages, 5 461 on 64 KiB ones).</summary>
  private static List<Row> UpcaseRows(int rowBytes) {
    var table = new byte[0x20000];
    for (var c = 0; c < 0x10000; ++c) W16(table, c * 2, (ushort)char.ToUpperInvariant((char)c));
    foreach (var (unit, upper) in RefsFormatConstants.UpcaseExceptions) W16(table, unit * 2, upper);
    var rows = new List<Row> {
      new(U32Key(0), Encoding.ASCII.GetBytes("Upcase Table")),
      new(U32Key(1), [0, 0, 1, 0]),
    };
    var key = 2u;
    for (var at = 0; at < table.Length; at += rowBytes)
      rows.Add(new Row(U32Key(key++), table.AsSpan(at, Math.Min(rowBytes, table.Length - at)).ToArray()));
    return rows;
  }

  private static byte[] U32Key(uint key) {
    var bytes = new byte[4];
    BinaryPrimitives.WriteUInt32LittleEndian(bytes, key);
    return bytes;
  }

  private static int Align8(int value) => (value + 7) & ~7;
  private static ushort R16(byte[] b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o, 2));
  private static uint R32(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o, 4));
  private static void W16(byte[] b, int o, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o, 2), v);
  private static void W32(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o, 4), v);
  private static void W64(byte[] b, int o, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(o, 8), v);
}
