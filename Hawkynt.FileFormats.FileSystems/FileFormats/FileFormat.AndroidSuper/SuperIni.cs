using System.Globalization;
using System.Text;

namespace FileFormat.AndroidSuper;

/// <summary>
/// The <c>metadata.ini</c> rendering: everything about an image that is not a partition's contents.
/// Creating from an extracted image reads it back.
/// </summary>
internal sealed class SuperIni {
  public const string FileName = "metadata.ini";
  private const string Main = "super", Device = "device.", Group = "group.", Partition = "partition.";

  private static readonly (uint Bit, string Word)[] AttributeWords = [
    (SuperPartition.ReadOnly, "readonly"), (SuperPartition.Updated, "updated"), (SuperPartition.Disabled, "disabled"),
  ];

  private readonly List<(string Name, Dictionary<string, string> Values)> _sections = [];

  // ── rendering ────────────────────────────────────────────────────────

  /// <summary>Renders the main slot. Names are the completed ones; extents are for information.</summary>
  public static byte[] Render(SuperImage image) {
    var metadata = image.Main;
    var slot = image.MainSlot;
    var text = new StringBuilder();
    text.Append(CultureInfo.InvariantCulture, $"[{Main}]\nmetadata_version = 10.{metadata.MinorVersion}\n");
    text.Append(CultureInfo.InvariantCulture, $"metadata_max_size = {image.Geometry.MetadataMaxSize}\nmetadata_slot_count = {image.Geometry.SlotCount}\n");
    text.Append(CultureInfo.InvariantCulture, $"logical_block_size = {image.Geometry.BlockSize}\n");
    text.Append(CultureInfo.InvariantCulture, $"virtual_ab = {Flag(SuperMetadata.VirtualAbFlag)}\noverlays_active = {Flag(SuperMetadata.OverlaysActiveFlag)}\n");
    if (image.IsEmptyImage)
      text.Append("; definitions only: a super_empty.img holds no partition contents\n");
    foreach (var d in metadata.Devices)
      text.Append(CultureInfo.InvariantCulture, $"\n[{Device}{SuperMetadata.EffectiveName(d, slot)}]\nsize = {d.Size}\nalignment = {d.Alignment}\nalignment_offset = {d.AlignmentOffset}\nfirst_sector = {d.FirstSector}\n");
    foreach (var g in metadata.Groups)
      text.Append(CultureInfo.InvariantCulture, $"\n[{Group}{SuperMetadata.EffectiveName(g, slot)}]\nmaximum_size = {g.MaximumSize}\n");
    foreach (var p in metadata.Partitions) {
      var words = AttributeWords.Where(w => (p.Attributes & w.Bit) != 0).Select(w => w.Word).DefaultIfEmpty("none");
      text.Append(CultureInfo.InvariantCulture, $"\n[{Partition}{SuperMetadata.EffectiveName(p, slot)}]\ngroup = {SuperMetadata.EffectiveName(metadata.Groups[p.Group], slot)}\n");
      text.Append(CultureInfo.InvariantCulture, $"attributes = {string.Join(',', words)}\nsize = {p.Size}\n");
      text.Append(CultureInfo.InvariantCulture, $"extents = {string.Join(' ', p.Extents.Select(e => e.Type == SuperExtent.Zero ? $"zero+{e.Sectors}" : $"{e.Device}:{e.FirstSector}+{e.Sectors}"))}\n");
    }
    return Encoding.UTF8.GetBytes(text.ToString());

    int Flag(uint bit) => (metadata.Flags & bit) != 0 ? 1 : 0;
  }

  // ── parsing ──────────────────────────────────────────────────────────

  /// <summary>Reads a rendering or a hand-written part of one; sections keep their order.</summary>
  public static SuperIni Parse(ReadOnlySpan<byte> data) {
    var result = new SuperIni();
    foreach (var raw in Encoding.UTF8.GetString(data).TrimStart('\uFEFF').Split('\n')) {
      var line = raw.Trim();
      if (line.Length == 0 || line[0] is ';' or '#')
        continue;
      if (line[0] == '[' && line[^1] == ']')
        result._sections.Add((line[1..^1].Trim(), new(StringComparer.OrdinalIgnoreCase)));
      else if (line.IndexOf('=') is > 0 and var equals && result._sections.Count > 0)
        result._sections[^1].Values[line[..equals].Trim()] = line[(equals + 1)..].Trim();
      else
        throw new ArgumentException($"Android super: {FileName} has a line that is neither a [section] nor key = value: '{line}'.");
    }
    return result;
  }

  /// <summary>Partition names in the order they are to be created.</summary>
  public IEnumerable<string> PartitionNames => this._sections.Where(s => s.Name.StartsWith(Partition, StringComparison.Ordinal)).Select(s => s.Name[Partition.Length..]);

  /// <summary>
  /// The empty metadata these settings describe, as <c>lpmake</c> would begin it: 64 KiB of metadata,
  /// two slots, 4 KiB blocks and 1 MiB alignment unless stated, and a device just large enough for
  /// partitions of <paramref name="sizes"/>.
  /// </summary>
  /// <exception cref="ArgumentException">A setting is not one the format allows.</exception>
  public SuperMetadata NewMetadata(IReadOnlyCollection<long> sizes) {
    var main = this.Section(Main);
    var geometry = new SuperGeometry((int)Number(main, "metadata_max_size", 65536, int.MaxValue), (int)Number(main, "metadata_slot_count", 2, 1 << 16), (int)Number(main, "logical_block_size", 4096, 1 << 30));
    if (!geometry.IsValid)
      throw new ArgumentException($"Android super: metadata_max_size (at least {SuperMetadata.ExpandedHeaderSize}) and logical_block_size must be multiples of {SuperMetadata.SectorSize}, metadata_slot_count at least 1.");
    var metadata = new SuperMetadata(geometry) {
      Flags = (Number(main, "virtual_ab", 0, 1) != 0 ? SuperMetadata.VirtualAbFlag : 0) | (Number(main, "overlays_active", 0, 1) != 0 ? SuperMetadata.OverlaysActiveFlag : 0),
      MinorVersion = main.GetValueOrDefault("metadata_version", "10.0") switch {
        "10.0" => 0, "10.1" => 1, "10.2" => 2,
        var other => throw new ArgumentException($"Android super: metadata_version {other} is not 10.0, 10.1 or 10.2."),
      },
    };

    var devices = this._sections.Where(s => s.Name.StartsWith(Device, StringComparison.Ordinal)).ToList();
    if (devices.Count > 1)
      throw new ArgumentException("Android super: a set over several block devices is read, not written.");
    var (name, values) = devices.Count == 0 ? (Device + "super", new Dictionary<string, string>()) : devices[0];
    var alignment = Number(values, "alignment", 1 << 20, uint.MaxValue);
    var alignmentOffset = Number(values, "alignment_offset", 0, uint.MaxValue);
    if (alignment % geometry.BlockSize != 0 || alignmentOffset % SuperMetadata.SectorSize != 0)
      throw new ArgumentException($"Android super: the alignment must be a multiple of the block size {geometry.BlockSize}, its offset of {SuperMetadata.SectorSize}.");
    // lpmake's own sum: a full unit of alignment is added even when the metadata ends on one.
    var size = geometry.MetadataEnd;
    if (alignment > 0)
      size += alignment - size % alignment;
    size = SuperMetadata.AlignUp(checked(size + sizes.Count * alignment + sizes.Sum(s => SuperMetadata.AlignUp(s, geometry.BlockSize))), geometry.BlockSize);
    if (values.ContainsKey("size"))
      size = Number(values, "size", 0, long.MaxValue);
    var first = SuperMetadata.AlignUp(geometry.MetadataEnd, alignment > 0 ? alignment : geometry.BlockSize);
    if (size % geometry.BlockSize != 0 || size < first)
      throw new ArgumentException($"Android super: the device size {size} must be a multiple of {geometry.BlockSize} and at least {first}.");
    metadata.Devices.Add(new(first / SuperMetadata.SectorSize, (uint)alignment, (uint)alignmentOffset, size, CheckedName(name[Device.Length..]), 0));

    metadata.Groups.Add(new(SuperMetadata.DefaultGroup, 0, 0));
    foreach (var (section, settings) in this._sections.Where(s => s.Name.StartsWith(Group, StringComparison.Ordinal))) {
      var group = new SuperGroup(CheckedName(section[Group.Length..]), 0, Number(settings, "maximum_size", 0, long.MaxValue));
      var known = metadata.Groups.FindIndex(g => g.Name == group.Name);
      if (known < 0) metadata.Groups.Add(group);
      else metadata.Groups[known] = group;
    }
    return metadata;
  }

  /// <summary>Attributes and group a partition is to have; those given where the settings say nothing.</summary>
  public (uint Attributes, int Group) PartitionSettings(string name, SuperMetadata metadata, int slot, (uint Attributes, int Group) otherwise) {
    var values = this.Section(Partition + name);
    if (values.TryGetValue("attributes", out var words)) {
      otherwise.Attributes &= SuperPartition.SlotSuffixed;
      foreach (var word in words.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Where(w => w != "none"))
        otherwise.Attributes |= AttributeWords.FirstOrDefault(w => w.Word == word) is { Bit: > 0 and var bit } ? bit
          : throw new ArgumentException($"Android super: '{word}' is not an attribute of a partition (none, readonly, updated, disabled).");
    }
    if (values.TryGetValue("group", out var group)) {
      otherwise.Group = metadata.Groups.FindIndex(g => SuperMetadata.EffectiveName(g, slot) == group);
      if (otherwise.Group < 0)
        throw new ArgumentException($"Android super: partition '{name}' names the group '{group}', which is not defined.");
    }
    return otherwise;
  }

  /// <summary>Refuses a name the 36-byte field cannot hold, or that would not come back as a file.</summary>
  public static string CheckedName(string name)
    => name.Length is > 0 and <= SuperMetadata.NameSize && name.All(c => c is > ' ' and < '\x7F' and not ('/' or '\\' or ':'))
      ? name
      : throw new ArgumentException($"Android super: '{name}' cannot be a name: 1 to {SuperMetadata.NameSize} printable ASCII characters without '/', '\\' and ':'.");

  private Dictionary<string, string> Section(string name) => this._sections.Find(s => s.Name == name).Values ?? [];

  private static long Number(Dictionary<string, string> values, string key, long otherwise, long limit)
    => !values.TryGetValue(key, out var text) ? otherwise
      : long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value <= limit ? value
      : throw new ArgumentException($"Android super: {key} = {text} in {FileName} is not a number up to {limit}.");
}
