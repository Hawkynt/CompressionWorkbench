using System.Globalization;
using System.Text;

namespace Compression.Core.DiskImage.Lvm;

/// <summary>
/// One section of LVM2 metadata text: named values and named sub-sections, in file order.
/// Grammar: <c>docs/LVM2-ON-DISK.md</c>, "Text".
/// </summary>
internal sealed class LvmConfigSection {
  /// <summary>Deeper nesting than any metadata lvm2 writes (it uses four levels).</summary>
  private const int MaxDepth = 32;

  private readonly Dictionary<string, IReadOnlyList<object>> _values = new(StringComparer.Ordinal);
  private readonly List<KeyValuePair<string, LvmConfigSection>> _sections = [];

  /// <summary>The sub-sections in file order.</summary>
  public IReadOnlyList<KeyValuePair<string, LvmConfigSection>> Sections => this._sections;

  /// <summary>Whether a value of this name is present.</summary>
  public bool Has(string name) => this._values.ContainsKey(name);

  /// <summary>The first sub-section of this name, or null.</summary>
  public LvmConfigSection? Section(string name) => this._sections.FirstOrDefault(s => s.Key == name).Value;

  /// <summary>The value as a list; empty when absent. Items are <see cref="long"/>, <see cref="double"/> or <see cref="string"/>.</summary>
  public IReadOnlyList<object> List(string name) => this._values.GetValueOrDefault(name) ?? [];

  /// <summary>A string value, or null.</summary>
  public string? Text(string name) => this.List(name) is [string s] ? s : null;

  /// <summary>A non-negative integer value.</summary>
  /// <exception cref="InvalidDataException">The value is absent, negative or not an integer.</exception>
  public long Number(string name)
    => this.List(name) is [long n and >= 0] ? n : throw new InvalidDataException($"LVM2: '{name}' is missing or not a number.");

  /// <summary>A non-negative integer value, or <paramref name="fallback"/> when absent.</summary>
  public long Number(string name, long fallback) => this.Has(name) ? this.Number(name) : fallback;

  /// <summary>Parses a whole metadata text; the result is its unnamed outermost section.</summary>
  /// <exception cref="InvalidDataException">The text does not follow the grammar.</exception>
  public static LvmConfigSection Parse(string text) {
    var position = 0;
    var root = ParseBody(text, ref position, 0);
    return position >= text.Length ? root : throw Error(position, "unexpected '}'");
  }

  private static LvmConfigSection ParseBody(string text, ref int position, int depth) {
    if (depth > MaxDepth)
      throw Error(position, "sections nested too deeply");

    var result = new LvmConfigSection();
    while (true) {
      SkipSpace(text, ref position);
      if (position >= text.Length || text[position] == '}')
        return result;

      var name = text[position] is '"' or '\'' ? Quoted(text, ref position) : Bare(text, ref position, "={}#");
      SkipSpace(text, ref position);
      switch (position < text.Length ? text[position] : '\0') {
        case '=':
          ++position;
          result._values[name] = Value(text, ref position);
          break;
        case '{':
          ++position;
          var section = ParseBody(text, ref position, depth + 1);
          if (position >= text.Length)
            throw Error(position, $"section '{name}' is not closed");
          ++position;
          result._sections.Add(new(name, section));
          break;
        default:
          throw Error(position, $"expected '=' or '{{' after '{name}'");
      }
    }
  }

  private static IReadOnlyList<object> Value(string text, ref int position) {
    SkipSpace(text, ref position);
    if (position >= text.Length || text[position] != '[')
      return [Scalar(text, ref position)];

    ++position;
    var items = new List<object>();
    while (true) {
      SkipSpace(text, ref position);
      if (position < text.Length && text[position] == ']') {
        ++position;
        return items;
      }
      items.Add(Scalar(text, ref position));
      SkipSpace(text, ref position);
      if (position < text.Length && text[position] == ',')
        ++position;
      else if (position >= text.Length || text[position] != ']')
        throw Error(position, "expected ',' or ']'");
    }
  }

  private static object Scalar(string text, ref int position) {
    SkipSpace(text, ref position);
    if (position < text.Length && text[position] is '"' or '\'')
      return Quoted(text, ref position);

    var token = Bare(text, ref position, ",]{}#");
    if (long.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
      return integer;
    return double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) ? real : token;
  }

  private static string Quoted(string text, ref int position) {
    var quote = text[position++];
    var result = new StringBuilder();
    for (; position < text.Length; ++position) {
      var c = text[position];
      if (c == quote) {
        ++position;
        return result.ToString();
      }
      if (c == '\\' && quote == '"' && position + 1 < text.Length)
        c = text[++position];
      result.Append(c);
    }
    throw Error(position, "string is not closed");
  }

  private static string Bare(string text, ref int position, string terminators) {
    var start = position;
    while (position < text.Length && !char.IsWhiteSpace(text[position]) && !terminators.Contains(text[position]))
      ++position;
    return position > start ? text[start..position] : throw Error(position, "expected a name or a value");
  }

  private static void SkipSpace(string text, ref int position) {
    for (; position < text.Length; ++position)
      if (text[position] == '#')
        while (position + 1 < text.Length && text[position + 1] != '\n')
          ++position;
      else if (!char.IsWhiteSpace(text[position]))
        return;
  }

  private static InvalidDataException Error(int position, string what) => new($"LVM2: metadata text, character {position}: {what}.");
}
