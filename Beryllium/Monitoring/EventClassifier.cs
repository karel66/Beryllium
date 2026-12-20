using System.Text;

using Beryllium.API;
using Beryllium.Ldap;

namespace Beryllium.Monitoring
{
    /// <summary>What one eDirectory event means as a directory change, before the scope and filter checks.</summary>
    /// <param name="Attribute">For value events: the attribute and the value added or removed.</param>
    public sealed record ClassifiedEvent(DirectoryChangeType ChangeType, string Dn, string? PreviousDn, AttributeChange? Attribute);

    /// <summary>
    /// Maps a single eDirectory event to a change, with no state: every event stands on its own.
    /// Behaviour observed on eDirectory 9 that this relies on:
    ///  - a move sends MoveDestEntry (new DN only) and then MoveSourceEntry (old DN, with the full new DN in NewDn),
    ///    so the move is reported from MoveSourceEntry and MoveDestEntry is skipped;
    ///  - an LDAP password change sends ChangePassword plus value events on privateKey/publicKey, so password
    ///    changes are reported from ChangePassword and value events on password attributes are never reported.
    /// </summary>
    public static class EventClassifier
    {
        /// <returns>Null when the event is not reported (no entry, the other half of a move, or a password value).</returns>
        public static ClassifiedEvent? Classify(EdirEvent e, ISet<string> passwordAttributes)
        {
            if (string.IsNullOrEmpty(e.Entry))
            {
                return null;
            }

            switch ((EdirEventType)e.EventType)
            {
                case EdirEventType.CreateEntry:
                    return new(DirectoryChangeType.Add, e.Entry, null, null);

                case EdirEventType.DeleteEntry:
                    return new(DirectoryChangeType.Delete, e.Entry, null, null);

                case EdirEventType.RenameEntry:
                    return new(DirectoryChangeType.ModDn, ResolveNewDn(e.Entry, e.NewDn), e.Entry, null);

                case EdirEventType.MoveSourceEntry:
                    return IsOtherDn(e.NewDn, e.Entry) ? new(DirectoryChangeType.ModDn, e.NewDn!, e.Entry, null) : null;

                case EdirEventType.MoveDestEntry:
                    return null; // reported from the MoveSourceEntry that follows

                case EdirEventType.ChangePassword:
                    return new(DirectoryChangeType.PasswordChange, e.Entry, null, null);

                case EdirEventType.AddValue:
                case EdirEventType.DeleteValue:
                case EdirEventType.DeleteAttribute:
                    {
                        if (string.IsNullOrEmpty(e.Attribute) || passwordAttributes.Contains(e.Attribute))
                        {
                            return null;
                        }

                        string[] value = e.Value is { Length: > 0 } ? [ValueFormatter.Format(e.Value, e.Syntax)] : [];
                        AttributeChange change = (EdirEventType)e.EventType == EdirEventType.AddValue
                            ? new AttributeChange(e.Attribute, AttributeChangeKind.Added, value, [])
                            : new AttributeChange(e.Attribute, AttributeChangeKind.Removed, [], value); // DeleteAttribute: no value
                        return new(DirectoryChangeType.Modify, e.Entry, null, change);
                    }

                default:
                    return new(DirectoryChangeType.Other, e.Entry, null, null);
            }
        }

        /// <summary>
        /// False for event types whose timestamp is that of the value or entry being changed (when it was created),
        /// not of the change: DeleteValue, RenameEntry and MoveSourceEntry (observed on eDirectory 9).
        /// </summary>
        public static bool TimestampIsChangeTime(int eventType) => (EdirEventType)eventType is not
            (EdirEventType.DeleteValue or EdirEventType.RenameEntry or EdirEventType.MoveSourceEntry);

        /// <summary>Rename events may carry a full DN or only the new RDN.</summary>
        internal static string ResolveNewDn(string oldDn, string? newName)
        {
            if (string.IsNullOrEmpty(newName))
            {
                return oldDn;
            }

            if (DN.Parent(newName) is not null)
            {
                return newName;
            }

            string? parent = DN.Parent(oldDn);
            return parent is null ? newName : $"{newName},{parent}";
        }

        private static bool IsOtherDn(string? name, string dn) =>
            !string.IsNullOrEmpty(name) && name.Contains('=') && DN.Parent(name) is not null && !DN.Comparer.Equals(name, dn);
    }

    /// <summary>Renders attribute values for reports.</summary>
    public static class ValueFormatter
    {
        private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

        // RFC 4517 and Novell eDirectory binary syntaxes (Binary, Certificate, Certificate List/Pair, JPEG, Octet String).
        private static readonly HashSet<string> BinarySyntaxes = new(StringComparer.OrdinalIgnoreCase)
        {
            "1.3.6.1.4.1.1466.115.121.1.5",
            "1.3.6.1.4.1.1466.115.121.1.8",
            "1.3.6.1.4.1.1466.115.121.1.9",
            "1.3.6.1.4.1.1466.115.121.1.10",
            "1.3.6.1.4.1.1466.115.121.1.28",
            "1.3.6.1.4.1.1466.115.121.1.40",
            "2.16.840.1.113719.1.1.5.1.9",
            "Octet String",
            "Stream",
        };

        /// <summary>UTF-8 text when the syntax is not binary and the bytes are printable text, otherwise "base64:...".</summary>
        public static string Format(byte[] value, string? syntax = null)
        {
            if (syntax is null || !BinarySyntaxes.Contains(syntax))
            {
                try
                {
                    string text = StrictUtf8.GetString(value);
                    if (text.Length > 1 && text[^1] == '\0')
                    {
                        text = text[..^1];
                    }

                    if (text.All(c => !char.IsControl(c) || c is '\r' or '\n' or '\t'))
                    {
                        return text;
                    }
                }
                catch (DecoderFallbackException)
                {
                }
            }
            return "base64:" + Convert.ToBase64String(value);
        }
    }
}