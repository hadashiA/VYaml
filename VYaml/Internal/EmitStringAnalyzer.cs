using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using VYaml.Emitter;

namespace VYaml.Internal
{
    readonly struct EmitStringInfo
    {
        public readonly int Lines;
        public readonly bool NeedsQuotes;
        public readonly bool IsReservedWord;

        /// <summary>
        /// The value can only be written as a double quoted scalar.
        /// </summary>
        public readonly bool NeedsDoubleQuotes;

        public EmitStringInfo(int lines, bool needsQuotes, bool isReservedWord, bool needsDoubleQuotes = false)
        {
            Lines = lines;
            NeedsQuotes = needsQuotes;
            IsReservedWord = isReservedWord;
            NeedsDoubleQuotes = needsDoubleQuotes;
        }

        public ScalarStyle SuggestScalarStyle(YamlEmitOptions options)
        {
            if (NeedsDoubleQuotes)
            {
                return ScalarStyle.DoubleQuoted;
            }

            return Lines <= 1
                ? NeedsQuotes
                    ? options.StringQuoteStyle
                    : ScalarStyle.Plain
                : ScalarStyle.Literal;
        }
    }

    static class EmitStringAnalyzer
    {
        [ThreadStatic]
        static StringBuilder? stringBuilderThreadStatic;

        static char[] whiteSpaces =
        {
            ' ', ' ', ' ', ' ', ' ', ' ', ' ', ' ',
            ' ', ' ', ' ', ' ', ' ', ' ', ' ', ' ',
            ' ', ' ', ' ', ' ', ' ', ' ', ' ', ' ',
            ' ', ' ', ' ', ' ', ' ', ' ', ' ', ' ',
        };

        public static EmitStringInfo Analyze(ReadOnlySpan<char> value)
        {
            if (value.Length <= 0)
            {
                return new EmitStringInfo(0, true, false);
            }

            var isReservedWord = IsReservedWord(value);

            var first = value[0];
            var last = value[^1];

            var needsQuotes = isReservedWord ||
                              first == YamlCodes.Space ||
                              last == YamlCodes.Space ||
                              first is '&' or '*' or '?' or '|' or '-' or '<' or '>' or '=' or '!' or '%' or '@' or '.' ||
                              IsNumber(value);

            // Tabs at both ends of a plain scalar are not part of its content
            var needsDoubleQuotes = first == '\t' || last == '\t';

            int numbers = 0;

            var lines = 1;
            for (var i = 0; i < value.Length; i++)
            {
                var ch = value[i];
                switch (ch)
                {
                    case '0':
                    case '1':
                    case '2':
                    case '3':
                    case '4':
                    case '5':
                    case '6':
                    case '7':
                    case '8':
                    case '9':
                        numbers++;
                        break;
                    case ':':
                    case '{':
                    case '}':
                    case '[':
                    case ']':
                    case ',':
                    case '#':
                    case '`':
                    case '"':
                    case '\'':
                        needsQuotes = true;
                        break;
                    case '\n':
                        lines++;
                        break;
                    case '\t':
                        break;
                    case '\r':
                        // A line break other than \r\n can't be preserved in a plain or literal scalar
                        if (i + 1 >= value.Length || value[i + 1] != '\n')
                        {
                            needsDoubleQuotes = true;
                        }
                        break;
                    case '\x7F':
                    case '\x85':
                    case '\x2028':
                    case '\x2029':
                    case '\xFEFF':
                        needsDoubleQuotes = true;
                        break;
                    default:
                        if (ch < ' ')
                        {
                            needsDoubleQuotes = true;
                        }
                        break;
                }
            }

            if (lines > 1)
            {
                // The indentation of a literal scalar is detected from its first non-empty line
                var firstNonLineBreak = value.TrimStart("\r\n".AsSpan());
                if (firstNonLineBreak.IsEmpty || firstNonLineBreak[0] is ' ' or '\t')
                {
                    needsDoubleQuotes = true;
                }
            }

            if (last == '\n')
            {
                lines--;

                // A single line is not written as a literal scalar, so its line break has to be escaped
                if (lines <= 1)
                {
                    needsDoubleQuotes = true;
                }
            }
            return new EmitStringInfo(lines, needsQuotes || numbers == value.Length, isReservedWord, needsDoubleQuotes);
        }

        internal static StringBuilder BuildLiteralScalar(ReadOnlySpan<char> originalValue, int indentCharCount)
        {
            var chompHint = '\0';
            if (originalValue.Length > 0 && originalValue[^1] == '\n')
            {
                if (originalValue[^2] == '\n' ||
                    (originalValue[^2] == '\r' && originalValue[^3] == '\n'))
                {
                    chompHint = '+';
                }
            }
            else
            {
                chompHint = '-';
            }

            var stringBuilder = (stringBuilderThreadStatic ??= new StringBuilder(1024)).Clear();
            stringBuilder.Append('|');
            if (chompHint > 0)
            {
                stringBuilder.Append(chompHint);
            }
            stringBuilder.Append('\n');
            AppendWhiteSpace(stringBuilder, indentCharCount);

            for (var i = 0; i < originalValue.Length; i++)
            {
                var ch = originalValue[i];
                stringBuilder.Append(ch);
                if (ch == '\n' && i < originalValue.Length - 1)
                {
                    AppendWhiteSpace(stringBuilder, indentCharCount);
                }
            }

            if (chompHint == '-')
            {
                stringBuilder.Append('\n');
            }
            return stringBuilder;
        }

        internal static StringBuilder BuildQuotedScalar(ReadOnlySpan<char> originalValue, bool doubleQuote = true)
        {
            var stringBuilder = GetStringBuilder();

            var quoteChar = doubleQuote ? '"' : '\'';
            stringBuilder.Append(quoteChar);

            foreach (var ch in originalValue)
            {
                switch (ch)
                {
                    case '"' when doubleQuote:
                        stringBuilder.Append("\\\"");
                        break;
                    case '\'' when !doubleQuote:
                        stringBuilder.Append("\\'");
                        break;
                    case '\0':
                        stringBuilder.Append("\\0");
                        break;
                    case '\x1':
                        stringBuilder.Append("\\u0001");
                        break;
                    case '\x2':
                        stringBuilder.Append("\\u0002");
                        break;
                    case '\x3':
                        stringBuilder.Append("\\u0003");
                        break;
                    case '\x4':
                        stringBuilder.Append("\\u0004");
                        break;
                    case '\x5':
                        stringBuilder.Append("\\u0005");
                        break;
                    case '\x6':
                        stringBuilder.Append("\\u0006");
                        break;
                    case '\x7':
                        stringBuilder.Append("\\a");
                        break;
                    case '\x8':
                        stringBuilder.Append("\\b");
                        break;
                    case '\x9':
                        stringBuilder.Append("\\t");
                        break;
                    case '\xA':
                        stringBuilder.Append("\\n");
                        break;
                    case '\xB':
                        stringBuilder.Append("\\v");
                        break;
                    case '\xC':
                        stringBuilder.Append("\\f");
                        break;
                    case '\xD':
                        stringBuilder.Append("\\r");
                        break;
                    case '\xE':
                        stringBuilder.Append("\\u000e");
                        break;
                    case '\x5C':
                        stringBuilder.Append("\\\\");
                        break;
                    case '\x85':
                        stringBuilder.Append("\\N");
                        break;
                    case '\xA0':
                        stringBuilder.Append("\\_");
                        break;
                    case '\x2028':
                        stringBuilder.Append("\\L");
                        break;
                    case '\x2029':
                        stringBuilder.Append("\\P");
                        break;
                    case '\xF':
                        stringBuilder.Append("\\u000f");
                        break;
                    case '\x10':
                        stringBuilder.Append("\\u0010");
                        break;
                    case '\x11':
                        stringBuilder.Append("\\u0011");
                        break;
                    case '\x12':
                        stringBuilder.Append("\\u0012");
                        break;
                    case '\x13':
                        stringBuilder.Append("\\u0013");
                        break;
                    case '\x14':
                        stringBuilder.Append("\\u0014");
                        break;
                    case '\x15':
                        stringBuilder.Append("\\u0015");
                        break;
                    case '\x16':
                        stringBuilder.Append("\\u0016");
                        break;
                    case '\x17':
                        stringBuilder.Append("\\u0017");
                        break;
                    case '\x18':
                        stringBuilder.Append("\\u0018");
                        break;
                    case '\x19':
                        stringBuilder.Append("\\u0019");
                        break;
                    case '\x1A':
                        stringBuilder.Append("\\u001a");
                        break;
                    case '\x1B':
                        stringBuilder.Append("\\u001b");
                        break;
                    case '\x1C':
                        stringBuilder.Append("\\u001c");
                        break;
                    case '\x1D':
                        stringBuilder.Append("\\u001d");
                        break;
                    case '\x1E':
                        stringBuilder.Append("\\u001e");
                        break;
                    case '\x1F':
                        stringBuilder.Append("\\u001f");
                        break;
                    case '\x7F':
                        stringBuilder.Append("\\u007F");
                        break;
                    case '\xFEFF':
                        stringBuilder.Append("\\uFEFF");
                        break;
                    default:
                        stringBuilder.Append(ch);
                        break;
                }
            }
            stringBuilder.Append(quoteChar);
            return stringBuilder;
        }

        static bool IsReservedWord(ReadOnlySpan<char> value)
        {
            switch (value.Length)
            {
                case 1:
                    if (value is ['~'])
                    {
                        return true;
                    }
                    break;
                case 4:
                    if (value.SequenceEqual("null") ||
                        value.SequenceEqual("null") ||
                        value.SequenceEqual("Null") ||
                        value.SequenceEqual("NULL") ||
                        value.SequenceEqual("true") ||
                        value.SequenceEqual("True") ||
                        value.SequenceEqual("TRUE"))
                    {
                        return true;
                    }
                    break;
                case 5:
                    if (value.SequenceEqual("false") ||
                        value.SequenceEqual("False") ||
                        value.SequenceEqual("FALSE"))
                    {
                        return true;
                    }
                    break;
            }
            return false;
        }

        /// <summary>
        /// Whether the value, written as a plain scalar, would be read as a number.
        /// Values that start with '-' or '.' are always quoted and don't need to be handled here.
        /// </summary>
        static bool IsNumber(ReadOnlySpan<char> value)
        {
            if (value[0] == '+')
            {
                value = value[1..];
            }
            else if (value.StartsWith("0x".AsSpan()))
            {
                return IsAllDigits(value[2..], 16);
            }
            else if (value.StartsWith("0o".AsSpan()))
            {
                return IsAllDigits(value[2..], 8);
            }

            if (value.Equals("infinity".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                value.Equals("nan".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                value.Equals(".inf".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var exponent = value.IndexOfAny('e', 'E');
            if (exponent >= 0)
            {
                var exponentDigits = value[(exponent + 1)..];
                if (!exponentDigits.IsEmpty && exponentDigits[0] is '+' or '-')
                {
                    exponentDigits = exponentDigits[1..];
                }
                if (!IsAllDigits(exponentDigits, 10))
                {
                    return false;
                }
                value = value[..exponent];
            }

            var point = value.IndexOf('.');
            if (point < 0)
            {
                return IsAllDigits(value, 10);
            }

            var integer = value[..point];
            var fraction = value[(point + 1)..];
            return (!integer.IsEmpty || !fraction.IsEmpty) &&
                   (integer.IsEmpty || IsAllDigits(integer, 10)) &&
                   (fraction.IsEmpty || IsAllDigits(fraction, 10));
        }

        static bool IsAllDigits(ReadOnlySpan<char> value, int radix)
        {
            foreach (var ch in value)
            {
                var digit = ch switch
                {
                    >= '0' and <= '9' => ch - '0',
                    >= 'a' and <= 'f' => ch - 'a' + 10,
                    >= 'A' and <= 'F' => ch - 'A' + 10,
                    _ => int.MaxValue,
                };
                if (digit >= radix)
                {
                    return false;
                }
            }
            return !value.IsEmpty;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static StringBuilder GetStringBuilder() =>
            (stringBuilderThreadStatic ??= new StringBuilder(1024)).Clear();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void AppendWhiteSpace(StringBuilder stringBuilder, int length)
        {
            if (length > whiteSpaces.Length)
            {
                whiteSpaces = Enumerable.Repeat(' ', length * 2).ToArray();
            }
            stringBuilder.Append(whiteSpaces.AsSpan(0, length));
        }
    }
}

