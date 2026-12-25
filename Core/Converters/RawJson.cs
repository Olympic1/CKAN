using System.Collections.Generic;

using Newtonsoft.Json;

namespace CKAN
{
    /// <summary>
    /// A piece of JSON text that hasn't been parsed yet.
    /// Splits an object into its properties by finding where each value ends,
    /// so big objects can be parsed in parallel and bad values can be skipped,
    /// without parsing everything into JTokens first.
    /// Meant for files that we generated ourselves; comments and single quoted
    /// strings are not supported.
    /// </summary>
    public readonly struct RawJson
    {
        public RawJson(string text)
            : this(text, 0, text.Length)
        {
        }

        private RawJson(string text, int start, int end)
        {
            this.text  = text;
            this.start = SkipWhitespace(text, start, end);
            this.end   = end;
        }

        /// <summary>
        /// true if there is no value here or if it's null, false otherwise
        /// </summary>
        public bool IsNull => start >= end
                              || (text[start] == 'n' && ToString().TrimEnd() == "null");

        /// <summary>
        /// Split this object into its properties.
        /// The contents of the values are not validated till they're deserialized.
        /// </summary>
        /// <returns>
        /// Sequence of the names and values of the properties
        /// </returns>
        /// <exception cref="JsonReaderException">Thrown if this isn't a complete JSON object</exception>
        public IEnumerable<KeyValuePair<string, RawJson>> Properties()
        {
            var pos = Expect('{', start);
            while (true)
            {
                pos = SkipWhitespace(text, pos, end);
                if (Peek(pos) == '}')
                {
                    if (SkipWhitespace(text, pos + 1, end) < end)
                    {
                        throw Error(pos + 1);
                    }
                    yield break;
                }
                var nameEnd    = SkipString(Expect('"', pos));
                var name       = Unquote(text.Substring(pos, nameEnd - pos));
                var valueStart = SkipWhitespace(text,
                                                Expect(':', SkipWhitespace(text, nameEnd, end)),
                                                end);
                var valueEnd   = SkipValue(valueStart);
                yield return new KeyValuePair<string, RawJson>(name,
                                                               new RawJson(text, valueStart, valueEnd));
                pos = SkipWhitespace(text, valueEnd, end);
                if (Peek(pos) != '}')
                {
                    pos = Expect(',', pos);
                }
            }
        }

        /// <summary>
        /// Parse this value
        /// </summary>
        /// <typeparam name="T">Type to parse it as</typeparam>
        /// <returns>The parsed object, or null if the value is null</returns>
        public T? Deserialize<T>() where T : class
            => IsNull ? null
                      : JsonConvert.DeserializeObject<T>(ToString(), settings);

        public override string ToString()
            => text.Substring(start, end - start);

        private int SkipValue(int pos)
        {
            switch (Peek(pos))
            {
                case '"':
                    return SkipString(pos + 1);

                case '{':
                case '[':
                    var depth = 0;
                    while (true)
                    {
                        switch (Peek(pos++))
                        {
                            case '"':
                                pos = SkipString(pos);
                                break;
                            case '{':
                            case '[':
                                ++depth;
                                break;
                            case '}':
                            case ']':
                                if (--depth == 0)
                                {
                                    return pos;
                                }
                                break;
                        }
                    }

                default:
                    var valueStart = pos;
                    while (Peek(pos) is not (',' or '}' or ']') && !char.IsWhiteSpace(text[pos]))
                    {
                        ++pos;
                    }
                    return pos > valueStart ? pos : throw Error(pos);
            }
        }

        /// <param name="pos">Position after the opening quote</param>
        /// <returns>Position after the closing quote</returns>
        private int SkipString(int pos)
        {
            while (true)
            {
                switch (Peek(pos++))
                {
                    case '\\':
                        ++pos;
                        break;
                    case '"':
                        return pos;
                }
            }
        }

        private static string Unquote(string quoted)
            => quoted.IndexOf('\\') < 0
                   ? quoted.Substring(1, quoted.Length - 2)
                   : JsonConvert.DeserializeObject<string>(quoted) ?? "";

        private static int SkipWhitespace(string text, int pos, int end)
        {
            while (pos < end && char.IsWhiteSpace(text[pos]))
            {
                ++pos;
            }
            return pos;
        }

        private char Peek(int pos)
            => pos < end ? text[pos] : throw Error(pos);

        private int Expect(char expected, int pos)
            => Peek(pos) == expected ? pos + 1 : throw Error(pos);

        private JsonReaderException Error(int pos)
            => new JsonReaderException(pos < end ? $"Unexpected character '{text[pos]}' at position {pos}"
                                                 : $"Unexpected end of JSON at position {pos}");

        private readonly string text;
        private readonly int    start;
        private readonly int    end;

        private static readonly JsonSerializerSettings settings = new JsonSerializerSettings()
        {
            DateTimeZoneHandling = DateTimeZoneHandling.Utc,
        };
    }
}
