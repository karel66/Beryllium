using System.Text;
using System.Text.RegularExpressions;

using Beryllium.Monitoring;

namespace Beryllium.Ldap
{
    /// <summary>What an LDIF change record does (RFC 2849 <c>changetype</c>).</summary>
    public enum LdifChangeType
    {
        Add,
        Delete,
        Modify,

        /// <summary><c>modrdn</c> or <c>moddn</c>: rename, move, or both.</summary>
        ModRdn,
    }

    /// <summary>One part of a <c>changetype: modify</c> record.</summary>
    public enum LdifModificationKind
    {
        Add,
        Delete,
        Replace,
    }

    /// <summary>An attribute and its values, in the order the script gives them. Values are raw bytes (base64 decoded).</summary>
    public sealed record LdifAttribute(string Name, IReadOnlyList<byte[]> Values);

    /// <summary>One <c>add:</c>, <c>delete:</c> or <c>replace:</c> part of a modify record.</summary>
    public sealed record LdifModification(LdifModificationKind Kind, string Attribute, IReadOnlyList<byte[]> Values);

    /// <summary>
    /// One change record of an LDIF script. <see cref="Number"/> and <see cref="Line"/> (1-based) say where it is, so an
    /// error can point at it without showing any value.
    /// </summary>
    public sealed class LdifRecord
    {
        public required int Number { get; init; }

        public required int Line { get; init; }

        public required string Dn { get; init; }

        public required LdifChangeType ChangeType { get; init; }

        /// <summary>The new entry's attributes (<see cref="LdifChangeType.Add"/>).</summary>
        public IReadOnlyList<LdifAttribute> Attributes { get; init; } = [];

        /// <summary>The changes (<see cref="LdifChangeType.Modify"/>).</summary>
        public IReadOnlyList<LdifModification> Modifications { get; init; } = [];

        /// <summary>The new RDN (<see cref="LdifChangeType.ModRdn"/>).</summary>
        public string? NewRdn { get; init; }

        public bool DeleteOldRdn { get; init; }

        /// <summary>The new parent (<see cref="LdifChangeType.ModRdn"/>), or null to stay under the same one.</summary>
        public string? NewSuperior { get; init; }

        /// <summary>The entry's DN after a <see cref="LdifChangeType.ModRdn"/>.</summary>
        public string? NewDn => this.NewRdn is null
            ? null
            : (this.NewSuperior ?? DN.Parent(this.Dn)) is { Length: > 0 } parent ? $"{this.NewRdn},{parent}" : this.NewRdn;

        /// <summary>Where the record is and what it does, e.g. "record 3 at line 14 (cn=jane,o=org, modify)". No values.</summary>
        public override string ToString() => $"record {this.Number} at line {this.Line} ({this.Dn}, {this.ChangeType.ToString().ToLowerInvariant()})";
    }

    /// <summary>A script that is not LDIF Beryllium applies. The message names the record and line, never a value.</summary>
    public sealed class LdifFormatException(string message, int record, int line) : FormatException(message)
    {
        public int Record { get; } = record;

        public int Line { get; } = line;
    }

    /// <summary>
    /// Reads the LDIF change records (RFC 2849) a receiver answers with. Records are separated by blank lines; lines are
    /// folded with a leading space; <c>#</c> starts a comment; <c>name:: </c> is base64; an optional <c>version: 1</c>
    /// comes first; lines end with <c>\n</c> or <c>\r\n</c>. Every record needs a <c>dn</c> and a <c>changetype</c>
    /// (content records are not applied). Not supported, so refused rather than half applied: <c>name:&lt; URL</c>
    /// values (a receiver must not make Beryllium read files), <c>control:</c> lines and <c>increment:</c>.
    /// The whole script is parsed before anything is applied.
    /// </summary>
    public static partial class LdifParser
    {
        /// <summary>The change records of <paramref name="text"/>, in order.</summary>
        /// <exception cref="LdifFormatException">The script is malformed or uses something not supported.</exception>
        public static IReadOnlyList<LdifRecord> Parse(string text)
        {
            List<LdifRecord> records = [];
            foreach (List<(int Line, string Text)> lines in Blocks(text))
            {
                records.Add(ParseRecord(records.Count + 1, lines));
            }
            return records;
        }

        /// <summary>True when <paramref name="text"/> has anything besides blank lines, comments and <c>version: 1</c>.</summary>
        public static bool HasRecords(string text)
        {
            try
            {
                return Blocks(text).Any();
            }
            catch (LdifFormatException)
            {
                return true; // something is there, even if it is malformed
            }
        }

        /// <summary>The records' logical lines (unfolded, without comments), with the line each starts on.</summary>
        private static IEnumerable<List<(int Line, string Text)>> Blocks(string text)
        {
            List<(int Line, string Text)> current = [];
            bool inComment = false, first = true;
            string[] lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].EndsWith('\r') ? lines[i][..^1] : lines[i];
                int number = i + 1;
                if (string.IsNullOrWhiteSpace(line))
                {
                    inComment = false;
                    if (current.Count > 0)
                    {
                        yield return current;
                        current = [];
                    }
                    continue;
                }
                if (line[0] == ' ')
                {
                    if (inComment)
                    {
                        continue;
                    }
                    if (current.Count == 0)
                    {
                        throw new LdifFormatException($"line {number}: a continuation line (starting with a space) follows no line.", 0, number);
                    }
                    current[^1] = (current[^1].Line, current[^1].Text + line[1..]);
                    continue;
                }
                inComment = line[0] == '#';
                if (inComment)
                {
                    continue;
                }
                if (first && current.Count == 0 && VersionLine().IsMatch(line))
                {
                    if (VersionLine().Match(line).Groups[1].Value != "1")
                    {
                        throw new LdifFormatException($"line {number}: only \"version: 1\" is supported.", 0, number);
                    }
                    first = false;
                    continue;
                }
                first = false;
                current.Add((number, line));
            }
            if (current.Count > 0)
            {
                yield return current;
            }
        }

        private static LdifRecord ParseRecord(int number, List<(int Line, string Text)> lines)
        {
            int start = lines[0].Line;
            List<(int Line, string Name, byte[]? Value, bool Separator)> parsed = [.. lines.Select(l => ParseLine(number, l.Line, l.Text))];

            (int _, string firstName, byte[]? dnValue, bool _) = parsed[0];
            if (!firstName.Equals("dn", StringComparison.OrdinalIgnoreCase))
            {
                throw Error(number, start, "it does not start with a dn line.");
            }
            string dn = Text(number, start, "dn", dnValue).Trim();
            if (dn.Length == 0)
            {
                throw Error(number, start, "the dn is empty.");
            }
            string at = $"record {number} at line {start} ({dn})";

            int index = 1;
            if (index < parsed.Count && parsed[index].Name.Equals("control", StringComparison.OrdinalIgnoreCase))
            {
                throw new LdifFormatException($"{at}: control lines are not supported.", number, parsed[index].Line);
            }
            if (index >= parsed.Count || !parsed[index].Name.Equals("changetype", StringComparison.OrdinalIgnoreCase))
            {
                throw new LdifFormatException($"{at}: no changetype after the dn; only change records are applied.", number, start);
            }
            string changeType = Text(number, parsed[index].Line, "changetype", parsed[index].Value).Trim().ToLowerInvariant();
            int changeLine = parsed[index].Line;
            index++;
            List<(int Line, string Name, byte[]? Value, bool Separator)> rest = parsed[index..];

            return changeType switch
            {
                "add" => ParseAdd(number, start, dn, at, rest),
                "delete" => rest.Count == 0
                    ? new LdifRecord { Number = number, Line = start, Dn = dn, ChangeType = LdifChangeType.Delete }
                    : throw new LdifFormatException($"{at}: a delete record has nothing after the changetype.", number, rest[0].Line),
                "modify" => ParseModify(number, start, dn, at, rest),
                "modrdn" or "moddn" => ParseModRdn(number, start, dn, at, rest),
                _ => throw new LdifFormatException($"{at}: changetype \"{changeType}\" is not add, delete, modify, modrdn or moddn.", number, changeLine),
            };
        }

        private static LdifRecord ParseAdd(int number, int start, string dn, string at, List<(int Line, string Name, byte[]? Value, bool Separator)> lines)
        {
            List<LdifAttribute> attributes = [];
            foreach ((int line, string name, byte[]? value, bool separator) in lines)
            {
                if (separator)
                {
                    throw new LdifFormatException($"{at}: \"-\" belongs in modify records only.", number, line);
                }
                CheckAttribute(number, line, at, name);
                int existing = attributes.FindIndex(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (existing < 0)
                {
                    attributes.Add(new LdifAttribute(name, [value!]));
                }
                else
                {
                    attributes[existing] = attributes[existing] with { Values = [.. attributes[existing].Values, value!] };
                }
            }
            if (attributes.Count == 0)
            {
                throw new LdifFormatException($"{at}: an add record needs at least one attribute.", number, start);
            }
            return new LdifRecord { Number = number, Line = start, Dn = dn, ChangeType = LdifChangeType.Add, Attributes = attributes };
        }

        private static LdifRecord ParseModify(int number, int start, string dn, string at, List<(int Line, string Name, byte[]? Value, bool Separator)> lines)
        {
            List<LdifModification> modifications = [];
            int i = 0;
            while (i < lines.Count)
            {
                (int line, string name, byte[]? value, bool separator) = lines[i];
                if (separator)
                {
                    throw new LdifFormatException($"{at}: line {line}: \"-\" without a modification before it.", number, line);
                }
                LdifModificationKind kind = name.ToLowerInvariant() switch
                {
                    "add" => LdifModificationKind.Add,
                    "delete" => LdifModificationKind.Delete,
                    "replace" => LdifModificationKind.Replace,
                    "increment" => throw new LdifFormatException($"{at}: line {line}: increment is not supported.", number, line),
                    _ => throw new LdifFormatException($"{at}: line {line}: expected add:, delete: or replace:, found \"{name}:\".", number, line),
                };
                string attribute = Text(number, line, name, value).Trim();
                CheckAttribute(number, line, at, attribute);
                List<byte[]> values = [];
                i++;
                while (i < lines.Count && !lines[i].Separator)
                {
                    if (!lines[i].Name.Equals(attribute, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new LdifFormatException(
                            $"{at}: line {lines[i].Line}: \"{lines[i].Name}:\" inside the {name} of {attribute}; end each modification with \"-\".",
                            number, lines[i].Line);
                    }
                    values.Add(lines[i].Value!);
                    i++;
                }
                i++; // the "-", or the end of the record (a missing last "-" is accepted)
                if (kind == LdifModificationKind.Add && values.Count == 0)
                {
                    throw new LdifFormatException($"{at}: line {line}: add of {attribute} has no values.", number, line);
                }
                modifications.Add(new LdifModification(kind, attribute, values));
            }
            if (modifications.Count == 0)
            {
                throw new LdifFormatException($"{at}: a modify record needs at least one modification.", number, start);
            }
            return new LdifRecord { Number = number, Line = start, Dn = dn, ChangeType = LdifChangeType.Modify, Modifications = modifications };
        }

        private static LdifRecord ParseModRdn(int number, int start, string dn, string at, List<(int Line, string Name, byte[]? Value, bool Separator)> lines)
        {
            string? newRdn = null, newSuperior = null;
            bool? deleteOldRdn = null;
            foreach ((int line, string name, byte[]? value, bool separator) in lines)
            {
                switch (separator ? "-" : name.ToLowerInvariant())
                {
                    case "newrdn" when newRdn is null:
                        newRdn = Text(number, line, name, value).Trim();
                        break;
                    case "deleteoldrdn" when deleteOldRdn is null:
                        deleteOldRdn = Text(number, line, name, value).Trim() switch
                        {
                            "0" => false,
                            "1" => true,
                            _ => throw new LdifFormatException($"{at}: line {line}: deleteoldrdn must be 0 or 1.", number, line),
                        };
                        break;
                    case "newsuperior" when newSuperior is null:
                        newSuperior = Text(number, line, name, value).Trim();
                        break;
                    default:
                        throw new LdifFormatException($"{at}: line {line}: \"{(separator ? "-" : name + ":")}\" is not expected here; " +
                            "a modrdn record has newrdn, deleteoldrdn and optionally newsuperior, once each.", number, line);
                }
            }
            if (string.IsNullOrEmpty(newRdn) || !newRdn.Contains('='))
            {
                throw new LdifFormatException($"{at}: a modrdn record needs a newrdn such as cn=name.", number, start);
            }
            if (deleteOldRdn is null)
            {
                throw new LdifFormatException($"{at}: a modrdn record needs deleteoldrdn: 0 or 1.", number, start);
            }
            if (newSuperior is { Length: 0 })
            {
                throw new LdifFormatException($"{at}: newsuperior is empty.", number, start);
            }
            return new LdifRecord
            {
                Number = number,
                Line = start,
                Dn = dn,
                ChangeType = LdifChangeType.ModRdn,
                NewRdn = newRdn,
                DeleteOldRdn = deleteOldRdn.Value,
                NewSuperior = newSuperior,
            };
        }

        /// <summary>A logical line: "-", or a name and its value (decoded from base64 after "::").</summary>
        private static (int Line, string Name, byte[]? Value, bool Separator) ParseLine(int number, int line, string text)
        {
            if (text.TrimEnd() == "-")
            {
                return (line, "-", null, true);
            }
            int colon = text.IndexOf(':');
            if (colon <= 0)
            {
                throw new LdifFormatException($"record {number}: line {line} is not \"name: value\".", number, line);
            }
            string name = text[..colon].Trim();
            string rest = text[(colon + 1)..];
            if (rest.StartsWith('<'))
            {
                throw new LdifFormatException($"record {number}: line {line}: values read from a URL (\"{name}:<\") are not supported.", number, line);
            }
            if (rest.StartsWith(':'))
            {
                try
                {
                    return (line, name, Convert.FromBase64String(rest[1..].Trim()), false);
                }
                catch (FormatException)
                {
                    throw new LdifFormatException($"record {number}: line {line}: the value of {name} is not valid base64.", number, line);
                }
            }
            return (line, name, Encoding.UTF8.GetBytes(rest.TrimStart(' ')), false);
        }

        private static string Text(int number, int line, string name, byte[]? value)
        {
            try
            {
                return StrictUtf8.GetString(value ?? []);
            }
            catch (DecoderFallbackException)
            {
                throw new LdifFormatException($"record {number}: line {line}: the {name} is not UTF-8 text.", number, line);
            }
        }

        private static void CheckAttribute(int number, int line, string at, string name)
        {
            if (!AttributeName().IsMatch(name))
            {
                throw new LdifFormatException($"{at}: line {line}: \"{name}\" is not an attribute name.", number, line);
            }
        }

        private static LdifFormatException Error(int number, int line, string what) =>
            new($"record {number} at line {line}: {what}", number, line);

        private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

        [GeneratedRegex(@"^version:\s*(\S*)\s*$", RegexOptions.IgnoreCase)]
        private static partial Regex VersionLine();

        // A name or OID, with options such as ;binary.
        [GeneratedRegex(@"^(?:[A-Za-z][A-Za-z0-9-]*|[0-9]+(?:\.[0-9]+)*)(?:;[A-Za-z0-9-]+)*$")]
        private static partial Regex AttributeName();
    }
}