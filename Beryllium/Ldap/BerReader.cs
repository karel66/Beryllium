using System.Text;

namespace Beryllium.Ldap
{
    /// <summary>Minimal BER reader for the fixed structures used by eDirectory event notifications.</summary>
    internal ref struct BerReader(ReadOnlySpan<byte> data)
    {
        public const byte Integer = 0x02;
        public const byte OctetString = 0x04;
        public const byte Enumerated = 0x0A;
        public const byte Sequence = 0x30;
        public const byte Set = 0x31;

        /// <summary>Bit of a tag that says the content is itself made of BER elements.</summary>
        public const byte ConstructedBit = 0x20;

        /// <summary>Bits of a tag that hold its number, without its class and <see cref="ConstructedBit"/>.</summary>
        public const byte TagNumberMask = 0x1F;

        private readonly ReadOnlySpan<byte> _data = data;
        private int _pos;

        public readonly bool HasMore => this._pos < this._data.Length;

        public readonly byte PeekTag() => this.HasMore ? this._data[this._pos] : throw new FormatException("Unexpected end of BER data.");

        /// <summary>Reads one element and returns its tag (the first byte of a longer one) and contents.</summary>
        public ReadOnlySpan<byte> ReadElement(out byte tag)
        {
            tag = PeekTag();
            this._pos++;
            if ((tag & TagNumberMask) == TagNumberMask)
            {
                // A tag number of 31 or more follows in bytes of its own; all but the last have the high bit set. No
                // structure read here has one, so the number is skipped and the element taken as unknown.
                while ((PeekTag() & 0x80) != 0)
                {
                    this._pos++;
                }
                this._pos++;
            }
            int length = ReadLength();
            if (length > this._data.Length - this._pos)
            {
                throw new FormatException($"BER element (tag 0x{tag:X2}) is longer than the remaining data.");
            }

            ReadOnlySpan<byte> content = this._data.Slice(this._pos, length);
            this._pos += length;
            return content;
        }

        public ReadOnlySpan<byte> ReadElement(byte expectedTag)
        {
            ReadOnlySpan<byte> content = ReadElement(out byte tag);
            return tag != expectedTag ? throw new FormatException($"Expected BER tag 0x{expectedTag:X2} but found 0x{tag:X2}.") : content;
        }

        public long ReadInteger() => DecodeInteger(ReadElement(Integer));

        public long ReadIntegerOrEnumerated()
        {
            ReadOnlySpan<byte> content = ReadElement(out byte tag);
            return tag is not (Integer or Enumerated)
                ? throw new FormatException($"Expected INTEGER or ENUMERATED but found tag 0x{tag:X2}.")
                : DecodeInteger(content);
        }

        public byte[] ReadOctetString() => ReadElement(OctetString).ToArray();

        public string ReadString() => DecodeString(ReadElement(OctetString));

        public BerReader ReadSequence() => new(ReadElement(Sequence));

        public static long DecodeInteger(ReadOnlySpan<byte> content)
        {
            if (content.Length is 0 or > 8)
            {
                throw new FormatException("Unsupported BER integer length.");
            }

            long value = (sbyte)content[0];
            for (int i = 1; i < content.Length; i++)
            {
                value = (value << 8) | content[i];
            }

            return value;
        }

        /// <summary>eDirectory strings are UTF-8; some carry a trailing NUL terminator.</summary>
        public static string DecodeString(ReadOnlySpan<byte> content) =>
            Encoding.UTF8.GetString(content).TrimEnd('\0');

        private int ReadLength()
        {
            if (!this.HasMore)
            {
                throw new FormatException("Unexpected end of BER data.");
            }

            int first = this._data[this._pos++];
            if (first < 0x80)
            {
                return first;
            }

            int count = first & 0x7F;
            if (count is 0 or > 4)
            {
                throw new FormatException("Unsupported BER length encoding.");
            }

            int length = 0;
            for (int i = 0; i < count; i++)
            {
                if (!this.HasMore)
                {
                    throw new FormatException("Unexpected end of BER data.");
                }

                length = (length << 8) | this._data[this._pos++];
            }
            return length < 0 ? throw new FormatException("Unsupported BER length encoding.") : length;
        }
    }
}