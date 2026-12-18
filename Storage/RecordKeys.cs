using System.Text;
using System.Text.Json;

namespace IndxServer.Storage
{
    /// <summary>
    /// Reads the key field's value out of a JSON record, as text: a string as it is, a number as
    /// its digits, which is the text the engine keeps for the key. The key field is read at the
    /// record's top level; a record without it, or with another kind of value there, gives null.
    /// A record that is not a JSON object, or not JSON, gives null too: what to make of it is the
    /// engine's to say.
    /// </summary>
    public static class RecordKeys
    {
        /// <summary>The key text of one record, or null when it names none.</summary>
        public static string? In(string record, string keyField) =>
            In(Encoding.UTF8.GetBytes(record), keyField);

        /// <summary>The key text of one record, or null when it names none.</summary>
        public static string? In(ReadOnlySpan<byte> record, string keyField)
        {
            try
            {
                var reader = new Utf8JsonReader(record, isFinalBlock: true, state: default);
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
                return KeyOfObject(ref reader, keyField);
            }
            catch (JsonException) { return null; }
        }

        /// <summary>
        /// The key texts of the records in a top-level JSON array, one entry per element in order,
        /// null for an element that names no key. Empty when the text is not an array.
        /// </summary>
        public static List<string?> InArray(ReadOnlySpan<byte> array, string keyField)
        {
            var keys = new List<string?>();
            try
            {
                var reader = new Utf8JsonReader(array, isFinalBlock: true, state: default);
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) return keys;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType == JsonTokenType.StartObject)
                        keys.Add(KeyOfObject(ref reader, keyField));
                    else
                    {
                        reader.Skip();
                        keys.Add(null);
                    }
                }
            }
            catch (JsonException) { }
            return keys;
        }

        /// <summary>
        /// Reads the object the reader stands at the start of through to its end, and gives the key
        /// field's value when it is a string or a number.
        /// </summary>
        private static string? KeyOfObject(ref Utf8JsonReader reader, string keyField)
        {
            string? key = null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                bool isKey = reader.ValueTextEquals(keyField);
                if (!reader.Read()) break;
                if (isKey && key == null)
                {
                    if (reader.TokenType == JsonTokenType.String)
                        key = reader.GetString();
                    else if (reader.TokenType == JsonTokenType.Number)
                        key = Encoding.UTF8.GetString(reader.ValueSpan);   // the reader is over one span, never a sequence
                    else
                        reader.Skip();
                }
                else
                    reader.Skip();
            }
            return key;
        }
    }
}
