using Beryllium.API;
using Beryllium.Ldap;
using Beryllium.Options;

namespace Beryllium.Monitoring
{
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
                case EdirEventType.MoveSourceEntry:
                    return NewDn(e) is { } newDn ? new(DirectoryChangeType.ModDn, newDn, e.Entry, null) : null;

                case EdirEventType.MoveDestEntry:
                    return null; // reported from the MoveSourceEntry that follows

                case EdirEventType.ChangePassword:
                    return new(DirectoryChangeType.PasswordChange, e.Entry, null, null);

                case EdirEventType.AddValue:
                case EdirEventType.DeleteValue:
                case EdirEventType.DeleteAttribute:
                    {
                        if (string.IsNullOrEmpty(e.Attribute) || IsPasswordAttribute(e.Attribute, passwordAttributes))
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

        /// <summary>The entry's DN after a rename or move; null for any other event, or a move that names no new DN.</summary>
        internal static string? NewDn(EdirEvent e) => (EdirEventType)e.EventType switch
        {
            EdirEventType.RenameEntry when !string.IsNullOrEmpty(e.Entry) => ResolveNewDn(e.Entry, e.NewDn),
            EdirEventType.MoveSourceEntry when !string.IsNullOrEmpty(e.Entry) && IsOtherDn(e.NewDn, e.Entry) => e.NewDn,
            _ => null,
        };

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

        private static bool IsPasswordAttribute(string attribute, ISet<string> passwordAttributes)
        {
            string name = BerylliumOptions.CanonicalAttribute(attribute);
            return passwordAttributes.Contains(name)
                || (name == "userPassword" && passwordAttributes.Contains(BerylliumOptions.UserPasswordOid));
        }

        private static bool IsOtherDn(string? name, string dn) =>
            !string.IsNullOrEmpty(name) && name.Contains('=') && DN.Parent(name) is not null && !DN.Comparer.Equals(name, dn);
    }
}