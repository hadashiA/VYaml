using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using VYaml.Internal;

namespace VYaml.Parser
{
    public class YamlTokenizerException(in Marker marker, string message) : YamlException($"{message} at {marker}");

    struct SimpleKeyState
    {
        public bool Possible;
        public bool Required;
        public int TokenNumber;
        public Marker Start;
        // Implicit keys of a flow mapping may span lines; those of a flow sequence pair or the block context may not.
        public bool InFlowMapping;
    }

    public ref struct Utf8YamlTokenizer
    {
        // IL2CPP does not emit GC write barriers for stores into static fields declared on a value type
        // (including ref structs). With the incremental GC enabled, objects stored there can be collected
        // while still referenced, so keep them on a reference type instead.
        static class Statics
        {
            // Byte sets that terminate a contiguous run of plain-scalar characters.
            // Used to bulk-copy runs instead of consuming one byte at a time.
            // Line breaks (Lf/Cr) are included so a run never spans multiple lines,
            // which keeps mark.Col advancement a simple addition.
#if NET8_0_OR_GREATER
            public static readonly System.Buffers.SearchValues<byte> PlainScalarStopBlock =
                System.Buffers.SearchValues.Create(
                [
                    YamlCodes.Space, YamlCodes.Tab, YamlCodes.Lf, YamlCodes.Cr,
                    YamlCodes.MapValueIndent,
                ]);

            public static readonly System.Buffers.SearchValues<byte> PlainScalarStopFlow =
                System.Buffers.SearchValues.Create(
                [
                    YamlCodes.Space, YamlCodes.Tab, YamlCodes.Lf, YamlCodes.Cr,
                    YamlCodes.MapValueIndent, YamlCodes.Comma,
                    YamlCodes.FlowSequenceStart, YamlCodes.FlowSequenceEnd,
                    YamlCodes.FlowMapStart, YamlCodes.FlowMapEnd,
                ]);
#else
            public static readonly byte[] PlainScalarStopBlock =
            [
                YamlCodes.Space, YamlCodes.Tab, YamlCodes.Lf, YamlCodes.Cr,
                YamlCodes.MapValueIndent,
            ];

            public static readonly byte[] PlainScalarStopFlow =
            [
                YamlCodes.Space, YamlCodes.Tab, YamlCodes.Lf, YamlCodes.Cr,
                YamlCodes.MapValueIndent, YamlCodes.Comma,
                YamlCodes.FlowSequenceStart, YamlCodes.FlowSequenceEnd,
                YamlCodes.FlowMapStart, YamlCodes.FlowMapEnd,
            ];
#endif

            // Byte sets that terminate a contiguous run of ordinary characters inside a
            // quoted scalar: blanks/line breaks (handled by the folding logic), the closing
            // quote and, for double quotes, the escape byte.
#if NET8_0_OR_GREATER
            public static readonly System.Buffers.SearchValues<byte> FlowScalarStopSingle =
                System.Buffers.SearchValues.Create(
                [
                    YamlCodes.Space, YamlCodes.Tab, YamlCodes.Lf, YamlCodes.Cr,
                    YamlCodes.SingleQuote,
                ]);

            public static readonly System.Buffers.SearchValues<byte> FlowScalarStopDouble =
                System.Buffers.SearchValues.Create(
                [
                    YamlCodes.Space, YamlCodes.Tab, YamlCodes.Lf, YamlCodes.Cr,
                    YamlCodes.DoubleQuote, (byte)'\\',
                ]);
#else
            public static readonly byte[] FlowScalarStopSingle =
            [
                YamlCodes.Space, YamlCodes.Tab, YamlCodes.Lf, YamlCodes.Cr,
                YamlCodes.SingleQuote,
            ];

            public static readonly byte[] FlowScalarStopDouble =
            [
                YamlCodes.Space, YamlCodes.Tab, YamlCodes.Lf, YamlCodes.Cr,
                YamlCodes.DoubleQuote, (byte)'\\',
            ];
#endif
        }

        public TokenType CurrentTokenType
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => currentToken.Type;
        }

        public Marker CurrentMark
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => mark;
        }

        SequenceReader<byte> reader;
        Marker mark;
        Token currentToken;

        bool streamStartProduced;
        bool streamEndProduced;
        byte currentCode;
        int indent;
        bool simpleKeyAllowed;
        int adjacentValueAllowedAt;
        int flowLevel;
        int tokensParsed;
        bool tokenAvailable;

        readonly InsertionQueue<Token> tokens;
        readonly ExpandBuffer<SimpleKeyState> simpleKeyCandidates;
        readonly ExpandBuffer<int> indents;
        ExpandBuffer<byte> lineBreaksBuffer;

        public Utf8YamlTokenizer(ReadOnlySequence<byte> sequence)
        {
            reader = new SequenceReader<byte>(sequence);
            mark = new Marker(0, 1, 0);

            indent = -1;
            flowLevel = 0;
            adjacentValueAllowedAt = 0;
            tokensParsed = 0;
            simpleKeyAllowed = false;
            streamStartProduced = false;
            streamEndProduced = false;
            tokenAvailable = false;

            currentToken = default;

            tokens = ThreadLocalObjectPool<InsertionQueue<Token>>.Rent(static () => new InsertionQueue<Token>(16));
            simpleKeyCandidates = ThreadLocalObjectPool<ExpandBuffer<SimpleKeyState>>.Rent(static () => new ExpandBuffer<SimpleKeyState>(16));
            indents = ThreadLocalObjectPool<ExpandBuffer<int>>.Rent(static () => new ExpandBuffer<int>(16));
            lineBreaksBuffer = ThreadLocalObjectPool<ExpandBuffer<byte>>.Rent(static () => new ExpandBuffer<byte>(64));

            reader.TryPeek(out currentCode);
        }

        // Deep copy for lookahead. The input is shared (immutable), but the clone owns its own working
        // buffers and scalars, so reading the clone never affects the source. Call ReturnPool() when done.
        internal Utf8YamlTokenizer(ref Utf8YamlTokenizer source)
        {
            reader = source.reader;
            mark = source.mark;
            currentToken = CloneToken(source.currentToken);
            streamStartProduced = source.streamStartProduced;
            streamEndProduced = source.streamEndProduced;
            currentCode = source.currentCode;
            indent = source.indent;
            simpleKeyAllowed = source.simpleKeyAllowed;
            adjacentValueAllowedAt = source.adjacentValueAllowedAt;
            flowLevel = source.flowLevel;
            tokensParsed = source.tokensParsed;
            tokenAvailable = source.tokenAvailable;

            tokens = ThreadLocalObjectPool<InsertionQueue<Token>>.Rent(static () => new InsertionQueue<Token>(16));
            for (var i = 0; i < source.tokens.Count; i++)
            {
                tokens.Enqueue(CloneToken(source.tokens[i]));
            }
            simpleKeyCandidates = ThreadLocalObjectPool<ExpandBuffer<SimpleKeyState>>.Rent(static () => new ExpandBuffer<SimpleKeyState>(16));
            simpleKeyCandidates.CopyFrom(source.simpleKeyCandidates);
            indents = ThreadLocalObjectPool<ExpandBuffer<int>>.Rent(static () => new ExpandBuffer<int>(16));
            indents.CopyFrom(source.indents);
            lineBreaksBuffer = ThreadLocalObjectPool<ExpandBuffer<byte>>.Rent(static () => new ExpandBuffer<byte>(64));
            lineBreaksBuffer.CopyFrom(source.lineBreaksBuffer);
        }

        // Scalars are pooled and returned on Read(), so they must not be shared. Other contents are immutable.
        static Token CloneToken(Token token) =>
            token.Content is Scalar scalar ? new Token(token.Type, scalar.CloneFromPool()) : token;

        internal void ReturnPool()
        {
            if (currentToken.Content is Scalar scalar)
            {
                ScalarPool.Shared.Return(scalar);
                currentToken = default;
            }
            while (tokens.Count > 0)
            {
                if (tokens.Dequeue().Content is Scalar queued)
                {
                    ScalarPool.Shared.Return(queued);
                }
            }
            tokens.Clear();
            ThreadLocalObjectPool<InsertionQueue<Token>>.Return(tokens);

            simpleKeyCandidates.Clear();
            ThreadLocalObjectPool<ExpandBuffer<SimpleKeyState>>.Return(simpleKeyCandidates);

            indents.Clear();
            ThreadLocalObjectPool<ExpandBuffer<int>>.Return(indents);

            lineBreaksBuffer.Clear();
            ThreadLocalObjectPool<ExpandBuffer<byte>>.Return(lineBreaksBuffer);
        }

        public bool Read()
        {
            if (streamEndProduced)
            {
                return false;
            }

            if (!tokenAvailable)
            {
                ConsumeMoreTokens();
            }

            if (currentToken.Content is Scalar scalar)
            {
                ScalarPool.Shared.Return(scalar);
            }
            currentToken = tokens.Dequeue();
            tokenAvailable = false;
            tokensParsed += 1;

            if (currentToken.Type == TokenType.StreamEnd)
            {
                streamEndProduced = true;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal T TakeCurrentTokenContent<T>() where T : ITokenContent
        {
            var result = currentToken;
            if (result.Content is Scalar scalar) {
                scalar.Type = currentToken.Type;
            }

            currentToken = default;
            return (T)result.Content!;
        }

        internal bool TrySkipUnityStrippedSymbol()
        {
            while (currentCode == YamlCodes.Space)
            {
                Advance(1);
            }
            if (reader.IsNext(YamlCodes.UnityStrippedSymbol))
            {
                Advance(YamlCodes.UnityStrippedSymbol.Length);
                return true;
            }
            return false;
        }

        void ConsumeMoreTokens()
        {
            while (true)
            {
                var needMore = tokens.Count <= 0;
                if (!needMore)
                {
                    StaleSimpleKeyCandidates();
                    for (var i = 0; i < simpleKeyCandidates.Length; i++)
                    {
                        ref var simpleKeyState = ref simpleKeyCandidates[i];
                        if (simpleKeyState.Possible && simpleKeyState.TokenNumber == tokensParsed)
                        {
                            needMore = true;
                            break;
                        }
                    }
                }
                if (!needMore)
                {
                    break;
                }
                ConsumeNextToken();
            }
            tokenAvailable = true;
        }

        void ConsumeNextToken()
        {
            if (!streamStartProduced)
            {
                ConsumeStreamStart();
                return;
            }

            // In a flow mapping, the value adjacent to ':' after a JSON-like key may follow separation
            // spaces, comments and line breaks (e.g. `{ "foo"\n  :bar }`).
            var adjacentValueAllowed = mark.Position == adjacentValueAllowedAt;
            SkipToNextToken();
            if (adjacentValueAllowed && flowLevel > 0 && simpleKeyCandidates[^1].InFlowMapping)
            {
                adjacentValueAllowedAt = mark.Position;
            }
            StaleSimpleKeyCandidates();
            UnrollIndent(mark.Col);

            if (reader.End)
            {
                ConsumeStreamEnd();
                return;
            }

            if (mark.Col == 0)
            {
                switch (currentCode)
                {
                    case (byte)'%':
                        ConsumeDirective();
                        return;
                    case (byte)'-' when reader.IsNext(YamlCodes.StreamStart) && IsEmptyNext(YamlCodes.StreamStart.Length):
                        ConsumeDocumentIndicator(TokenType.DocumentStart);
                        return;
                    case (byte)'.' when reader.IsNext(YamlCodes.DocStart) && IsEmptyNext(YamlCodes.DocStart.Length):
                        ConsumeDocumentIndicator(TokenType.DocumentEnd);
                        return;
                }
            }

            switch (currentCode)
            {
                case YamlCodes.FlowSequenceStart:
                    ConsumeFlowCollectionStart(TokenType.FlowSequenceStart);
                    break;
                case YamlCodes.FlowMapStart:
                    ConsumeFlowCollectionStart(TokenType.FlowMappingStart);
                    break;
                case YamlCodes.FlowSequenceEnd:
                    ConsumeFlowCollectionEnd(TokenType.FlowSequenceEnd);
                    break;
                case YamlCodes.FlowMapEnd:
                    ConsumeFlowCollectionEnd(TokenType.FlowMappingEnd);
                    break;
                case YamlCodes.Comma:
                    ConsumeFlowEntryStart();
                    break;
                case YamlCodes.BlockEntryIndent when !TryPeek(1, out var nextCode) ||
                                                     YamlCodes.IsEmpty(nextCode):
                    ConsumeBlockEntry();
                    break;
                case YamlCodes.ExplicitKeyIndent when !TryPeek(1, out var nextCode) ||
                                                      YamlCodes.IsEmpty(nextCode):
                    ConsumeComplexKeyStart();
                    break;
                case YamlCodes.MapValueIndent
                    when !TryPeek(1, out var nextCode) ||
                         YamlCodes.IsEmpty(nextCode) ||
                         (flowLevel > 0 && (YamlCodes.IsAnyFlowSymbol(nextCode) || mark.Position == adjacentValueAllowedAt)):
                    ConsumeValueStart();
                    break;
                case YamlCodes.Alias:
                    ConsumeAnchor(true);
                    break;
                case YamlCodes.Anchor:
                    ConsumeAnchor(false);
                    break;
                case YamlCodes.Tag:
                    ConsumeTag();
                    break;
                case YamlCodes.LiteralScalerHeader when flowLevel == 0:
                    ConsumeBlockScaler(true);
                    break;
                case YamlCodes.FoldedScalerHeader when flowLevel == 0:
                    ConsumeBlockScaler(false);
                    break;
                case YamlCodes.SingleQuote:
                    ConsumeFlowScaler(true);
                    break;
                case YamlCodes.DoubleQuote:
                    ConsumeFlowScaler(false);
                    break;
                // Plain Scaler
                case YamlCodes.BlockEntryIndent when !TryPeek(1, out var nextCode) ||
                                                     YamlCodes.IsBlank(nextCode):
                    ConsumePlainScalar();
                    break;
                case YamlCodes.MapValueIndent or YamlCodes.ExplicitKeyIndent
                    when flowLevel == 0 &&
                         (!TryPeek(1, out var nextCode) || YamlCodes.IsBlank(nextCode)):
                    ConsumePlainScalar();
                    break;
                case (byte)'%' or (byte)'@' or (byte)'`':
                    throw new YamlTokenizerException(in mark, $"Unexpected character: '{currentCode}'");
                default:
                    ConsumePlainScalar();
                    break;
            }
        }

        void ConsumeStreamStart()
        {
            indent = -1;
            streamStartProduced = true;
            simpleKeyAllowed = true;
            tokens.Enqueue(new Token(TokenType.StreamStart));
            simpleKeyCandidates.Add(new SimpleKeyState());
        }

        void ConsumeStreamEnd()
        {
            // force new line
            if (mark.Col != 0)
            {
                mark.Col = 0;
                mark.Line += 1;
            }
            UnrollIndent(-1);
            RemoveSimpleKeyCandidate();
            simpleKeyAllowed = false;
            tokens.Enqueue(new Token(TokenType.StreamEnd));
        }

        bool ConsumeBom()
        {
            if (reader.IsNext(YamlCodes.Utf8Bom))
            {
                bool isStreamStart = mark.Position == 0;
                Advance(YamlCodes.Utf8Bom.Length);
                // should BOM count towards col?
                mark.Col = 0;
                if (!isStreamStart)
                {
                    if (CurrentTokenType == TokenType.DocumentEnd ||
                        tokens.Count > 0 && tokens.Peek().Type == TokenType.DocumentEnd)
                    {
                        // explicitly ended document, fine
                    }
                    else if (reader.IsNext(YamlCodes.DocStart))
                    {
                        // fine, next is explicit directive-end/doc-start
                    }
                    else
                    {
                        throw new YamlTokenizerException(CurrentMark, "BOM must be at the beginning of the stream or document.");
                    }
                }
                return true;
            }

            // not BOM.
            return false;
        }

        void ConsumeDirective()
        {
            UnrollIndent(-1);
            RemoveSimpleKeyCandidate();
            simpleKeyAllowed = false;

            Advance(1);

            var name = ScalarPool.Shared.Rent();
            try
            {
                ConsumeDirectiveName(name);
                if (name.SequenceEqual(YamlCodes.YamlDirectiveName))
                {
                    ConsumeVersionDirectiveValue();
                }
                else if (name.SequenceEqual(YamlCodes.TagDirectiveName))
                {
                    ConsumeTagDirectiveValue();
                }
                else
                {
                    // Skip current line
                    while (!reader.End && !YamlCodes.IsLineBreak(currentCode))
                    {
                        Advance(1);
                    }

                    // TODO: This should be error ?
                    tokens.Enqueue(new Token(TokenType.TagDirective));
                }
            }
            finally
            {
                ScalarPool.Shared.Return(name);
            }

            while (YamlCodes.IsBlank(currentCode))
            {
                Advance(1);
            }

            if (currentCode == YamlCodes.Comment)
            {
                while (!reader.End && !YamlCodes.IsLineBreak(currentCode))
                {
                    Advance(1);
                }
            }

            if (!reader.End && !YamlCodes.IsLineBreak(currentCode))
            {
                throw new YamlTokenizerException(CurrentMark,
                    "While scanning a directive, did not find expected comment or line break");
            }

            // Eat a line break
            if (YamlCodes.IsLineBreak(currentCode))
            {
                ConsumeLineBreaks();
            }
        }

        void ConsumeDirectiveName(Scalar result)
        {
            while (YamlCodes.IsAlphaNumericDashOrUnderscore(currentCode))
            {
                result.Write(currentCode);
                Advance(1);
            }

            if (result.Length <= 0)
            {
                throw new YamlTokenizerException(CurrentMark,
                    "While scanning a directive, could not find expected directive name");
            }

            if (!reader.End && !YamlCodes.IsBlank(currentCode))
            {
                throw new YamlTokenizerException(CurrentMark,
                    "While scanning a directive, found unexpected non-alphabetical character");
            }
        }

        void ConsumeVersionDirectiveValue()
        {
            while (YamlCodes.IsBlank(currentCode))
            {
                Advance(1);
            }

            var major = ConsumeVersionDirectiveNumber();

            if (currentCode != '.')
            {
                throw new YamlTokenizerException(CurrentMark,
                    "while scanning a YAML directive, did not find expected digit or '.' character");
            }

            Advance(1);
            var minor = ConsumeVersionDirectiveNumber();
            tokens.Enqueue(new Token(TokenType.VersionDirective, new VersionDirective(major, minor)));
        }

        int ConsumeVersionDirectiveNumber()
        {
            var value = 0;
            var length = 0;
            while (YamlCodes.IsNumber(currentCode))
            {
                if (length + 1 > 9)
                {
                    throw new YamlTokenizerException(CurrentMark,
                        "While scanning a YAML directive, found exteremely long version number");
                }

                length++;
                value = value * 10 + YamlCodes.AsHex(currentCode);
                Advance(1);
            }

            if (length == 0)
            {
                throw new YamlTokenizerException(CurrentMark,
                    "While scanning a YAML directive, did not find expected version number");
            }
            return value;
        }

        void ConsumeTagDirectiveValue()
        {
            var handle = ScalarPool.Shared.Rent();
            var prefix = ScalarPool.Shared.Rent();
            try
            {
                // Eat whitespaces.
                while (YamlCodes.IsBlank(currentCode))
                {
                    Advance(1);
                }

                ConsumeTagHandle(true, handle);

                // Eat whitespaces
                if (!YamlCodes.IsBlank(currentCode))
                {
                    throw new YamlTokenizerException(CurrentMark,
                        "While scanning a TAG directive, did not find expected whitespace after tag handle.");
                }
                while (YamlCodes.IsBlank(currentCode))
                {
                    Advance(1);
                }

                ConsumeTagPrefix(prefix);

                if (YamlCodes.IsEmpty(currentCode) || reader.End)
                {
                    tokens.Enqueue(new Token(TokenType.TagDirective, new Tag(handle.ToString(), prefix.ToString())));
                }
                else
                {
                    throw new YamlTokenizerException(CurrentMark,
                        "While scanning TAG, did not find expected whitespace or line break");
                }
            }
            finally
            {
                ScalarPool.Shared.Return(handle);
                ScalarPool.Shared.Return(prefix);
            }
        }

        void ConsumeDocumentIndicator(TokenType tokenType)
        {
            UnrollIndent(-1);
            RemoveSimpleKeyCandidate();
            simpleKeyAllowed = false;
            Advance(3);

            // A document end marker may only be followed by a comment on its line (YAML 1.2, 9.1.4).
            if (tokenType == TokenType.DocumentEnd)
            {
                while (YamlCodes.IsBlank(currentCode))
                {
                    Advance(1);
                }
                if (!reader.End && !YamlCodes.IsLineBreak(currentCode) && currentCode != YamlCodes.Comment)
                {
                    throw new YamlTokenizerException(in mark,
                        "While scanning a document end marker, found unexpected content on the same line");
                }
            }

            tokens.Enqueue(new Token(tokenType));
        }

        void ConsumeFlowCollectionStart(TokenType tokenType)
        {
            // The indicators '[' and '{' may start a simple key.
            SaveSimpleKeyCandidate();
            IncreaseFlowLevel(tokenType == TokenType.FlowMappingStart);

            simpleKeyAllowed = true;

            Advance(1);
            tokens.Enqueue(new Token(tokenType));
        }

        void ConsumeFlowCollectionEnd(TokenType tokenType)
        {
            RemoveSimpleKeyCandidate();
            DecreaseFlowLevel();

            simpleKeyAllowed = false;

            Advance(1);
            // A flow collection is JSON-like too, so a value may follow its ':' without a space (e.g. `[ {JSON: like}:adjacent ]`).
            adjacentValueAllowedAt = mark.Position;
            tokens.Enqueue(new Token(tokenType));
        }

        void ConsumeFlowEntryStart()
        {
            RemoveSimpleKeyCandidate();
            simpleKeyAllowed = true;

            Advance(1);
            tokens.Enqueue(new Token(TokenType.FlowEntryStart));
        }

        void ConsumeBlockEntry()
        {
            if (flowLevel != 0)
            {
                throw new YamlTokenizerException(in mark, "'-' is only valid inside a block");
            }
            // Check if we are allowed to start a new entry.
            if (!simpleKeyAllowed)
            {
                throw new YamlTokenizerException(in mark, "Block sequence entries are not allowed in this context");
            }
            RollIndent(mark.Col, new Token(TokenType.BlockSequenceStart));
            RemoveSimpleKeyCandidate();
            simpleKeyAllowed = true;
            Advance(1);
            tokens.Enqueue(new Token(TokenType.BlockEntryStart));
        }

        void ConsumeComplexKeyStart()
        {
            if (flowLevel == 0)
            {
                // Check if we are allowed to start a new key (not necessarily simple).
                if (!simpleKeyAllowed)
                {
                    throw new YamlTokenizerException(in mark, "Mapping keys are not allowed in this context");
                }
                RollIndent(mark.Col, new Token(TokenType.BlockMappingStart));
            }
            RemoveSimpleKeyCandidate();

            simpleKeyAllowed = flowLevel == 0;
            Advance(1);
            tokens.Enqueue(new Token(TokenType.KeyStart));
        }

        void ConsumeValueStart()
        {
            ref var simpleKey = ref simpleKeyCandidates[^1];
            if (simpleKey.Possible)
            {
                // insert simple key
                var token = new Token(TokenType.KeyStart);
                tokens.Insert(simpleKey.TokenNumber - tokensParsed, token);

                // Add the BLOCK-MAPPING-START token if needed
                RollIndent(simpleKey.Start.Col, new Token(TokenType.BlockMappingStart), simpleKey.TokenNumber);
                ref var lastKey = ref simpleKeyCandidates[^1];
                lastKey.Possible = false;
                simpleKeyAllowed = false;
            }
            else
            {
                // The ':' indicator follows a complex key.
                if (flowLevel == 0)
                {
                    if (!simpleKeyAllowed)
                    {
                        throw new YamlTokenizerException(in mark, "Mapping values are not allowed in this context");
                    }
                    RollIndent(mark.Col, new Token(TokenType.BlockMappingStart));
                }
                simpleKeyAllowed = flowLevel == 0;
            }
            Advance(1);
            tokens.Enqueue(new Token(TokenType.ValueStart));
        }

        void ConsumeAnchor(bool alias)
        {
            SaveSimpleKeyCandidate();
            simpleKeyAllowed = false;

            var scalar = ScalarPool.Shared.Rent();
            scalar.Start = mark;
            Advance(1);

            // An anchor name runs until whitespace, a line break, a flow indicator or the end of input.
            // Spec: https://yaml.org/spec/1.2.2/#rule-ns-anchor-name
            while (!reader.End && YamlCodes.IsAnchorChar(currentCode))
            {
                scalar.Write(currentCode);
                Advance(1);
            }

            if (scalar.Length <= 0)
            {
                throw new YamlTokenizerException(mark,
                    "while scanning an anchor or alias, did not find expected alphabetic or numeric character");
            }

            scalar.End = mark;
            tokens.Enqueue(alias
                ? new Token(TokenType.Alias, scalar)
                : new Token(TokenType.Anchor, scalar));
        }

        void ConsumeTag()
        {
            SaveSimpleKeyCandidate();
            simpleKeyAllowed = false;

            var handle = ScalarPool.Shared.Rent();
            var suffix = ScalarPool.Shared.Rent();

            try
            {
                // Tag spec: https://yaml.org/spec/1.2.2/#rule-c-ns-tag-property
                // Check if the tag is in the canonical form (verbatim).
                if (TryPeek(1, out var nextCode) && nextCode == '<')
                {
                    // Spec: https://yaml.org/spec/1.2.2/#rule-c-verbatim-tag
                    // Eat '!<'
                    Advance(2);

                    while (TryConsumeUriChar(suffix)) { }

                    if (suffix.Length <= 0)
                    {
                        throw new YamlTokenizerException(mark, "While scanning a verbatim tag, did not find valid characters.");
                    }
                    if (currentCode != '>')
                    {
                        throw new YamlTokenizerException(mark, "While scanning a tag, did not find the expected '>'");
                    }

                    // Eat '>'
                    Advance(1);
                }
                else
                {
                    // The tag has either the '!suffix' or the '!handle!suffix'
                    ConsumeTagHandle(false, handle);
                    if (handle.Length >= 2 && handle.AsSpan()[^1] == '!')
                    {
                        // Spec: https://yaml.org/spec/1.2.2/#rule-c-ns-shorthand-tag
                        // if the handle is at least 2 long and ends with '!':
                        // it's either a Named Tag Handle or if '!!' - a Secondary Tag Handle
                        // There has to be a non-zero length suffix.
                        while (TryConsumeTagChar(suffix)) { }
                        if (suffix.Length <= 0)
                        {
                            throw new YamlTokenizerException(mark, "While scanning a tag, did not find any tag-shorthand suffix.");
                        }
                    }
                    else
                    {
                        // Spec: https://yaml.org/spec/1.2.2/#rule-c-ns-shorthand-tag
                        // It's either a Primary Tag Handle with Suffix, or a Non-Specific Tag '!'.
                        // Rewrite the handle into suffix except initial '!'
                        suffix.Write(handle.AsSpan(1, handle.Length - 1));
                        handle.Clear();
                        handle.Write((byte)'!');
                        // Now append any remaining suffix-valid characters to the suffix.
                        while (TryConsumeTagChar(suffix)) { }
                        if (suffix.Length <= 0)
                        {
                            // Spec: https://yaml.org/spec/1.2.2/#rule-c-non-specific-tag
                            // A special case: the '!' tag.  Set the handle to '' and the
                            // suffix to '!'.
                            (handle, suffix) = (suffix, handle);
                        }
                    }
                }

                if (YamlCodes.IsEmpty(currentCode) || reader.End || YamlCodes.IsAnyFlowSymbol(currentCode))
                {
                    // ex 7.2, an empty scalar can follow a secondary tag
                    tokens.Enqueue(new Token(TokenType.Tag, new Tag(handle.ToString(), suffix.ToString())));
                }
                else
                {
                    throw new YamlTokenizerException(mark,
                        "While scanning a tag, did not find expected whitespace or line break or flow");
                }
            }
            finally
            {
                ScalarPool.Shared.Return(handle);
                ScalarPool.Shared.Return(suffix);
            }
        }

        void ConsumeTagHandle(bool directive, Scalar buf)
        {
            if (currentCode != '!')
            {
                throw new YamlTokenizerException(mark,
                    "While scanning a tag, did not find expected '!'");
            }

            buf.Write(currentCode);
            Advance(1);

            while (YamlCodes.IsWordChar(currentCode))
            {
                buf.Write(currentCode);
                Advance(1);
            }

            // Check if the trailing character is '!' and copy it.
            if (currentCode == '!')
            {
                buf.Write(currentCode);
                Advance(1);
            }
            else if (directive)
            {
                if (!buf.SequenceEqual(stackalloc byte[] { (byte)'!' }))
                {
                    // It's either the '!' tag or not really a tag handle.  If it's a %TAG
                    // directive, it's an error.  If it's a tag token, it must be a part of
                    // URI.
                    throw new YamlTokenizerException(mark, "While parsing a tag directive, did not find expected '!'");
                }
            }
        }

        void ConsumeTagPrefix(Scalar prefix)
        {
            // Spec: https://yaml.org/spec/1.2.2/#rule-ns-tag-prefix
            if (currentCode == YamlCodes.Tag)
            {
                // https://yaml.org/spec/1.2.2/#rule-c-ns-local-tag-prefix
                prefix.Write(currentCode);
                Advance(1);

                while (TryConsumeUriChar(prefix)) { }
            }
            else if (YamlCodes.IsTagChar(currentCode))
            {
                // https://yaml.org/spec/1.2.2/#rule-ns-global-tag-prefix
                prefix.Write(currentCode);
                Advance(1);

                while (TryConsumeUriChar(prefix)) { }
            }
            else
            {
                throw new YamlTokenizerException(mark, "While parsing a tag, did not find expected tag prefix");
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool TryConsumeUriChar(Scalar scalar)
        {
            if (currentCode == '%')
            {
                var toWrite =(stackalloc byte[4]);
                var width = ConsumeUriEscapes(toWrite);
                scalar.Write(toWrite[..width]);
                return true;
            }
            else if (YamlCodes.IsUriChar(currentCode))
            {
                scalar.Write(currentCode);
                Advance(1);
                return true;
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool TryConsumeTagChar(Scalar scalar)
        {
            if (currentCode == '%')
            {
                var toWrite =(stackalloc byte[4]);
                var width = ConsumeUriEscapes(toWrite);
                scalar.Write(toWrite[..width]);
                return true;
            }
            else if (YamlCodes.IsTagChar(currentCode))
            {
                scalar.Write(currentCode);
                Advance(1);
                return true;
            }
            return false;
        }

        // TODO: Use Uri
        int ConsumeUriEscapes(scoped Span<byte> span)
        {
            var width = 0;
            var index = 0;
            while (!reader.End)
            {
                TryPeek(1, out var hexcode0);
                TryPeek(2, out var hexcode1);
                if (currentCode != '%' || !YamlCodes.IsHex(hexcode0) || !YamlCodes.IsHex(hexcode1))
                {
                    throw new YamlTokenizerException(mark, "While parsing a tag, did not find URI escaped octet");
                }

                var octet = (YamlCodes.AsHex(hexcode0) << 4) + YamlCodes.AsHex(hexcode1);
                if (width == 0)
                {
                    width = octet switch
                    {
                        _ when (octet & 0b1000_0000) == 0b0000_0000 => 1,
                        _ when (octet & 0b1110_0000) == 0b1100_0000 => 2,
                        _ when (octet & 0b1111_0000) == 0b1110_0000 => 3,
                        _ when (octet & 0b1111_1000) == 0b1111_0000 => 4,
                        _ => throw new YamlTokenizerException(mark,
                            "While parsing a tag, found an incorrect leading utf8 octet")
                    };
                    span[0] = (byte)octet;
                }
                else
                {
                    if ((octet & 0xc0) != 0x80)
                    {
                        throw new YamlTokenizerException(mark,
                            "While parsing a tag, found an incorrect trailing utf8 octet");
                    }
                    span[index] =(byte) octet;
                }

                Advance(3);
                index += 1;
                if (index == width)
                {
                    break;
                }
            }

            return width;
        }

        void ConsumeBlockScaler(bool literal)
        {
            SaveSimpleKeyCandidate();
            simpleKeyAllowed = true;

            var chomping = 0;
            var increment = 0;
            var blockIndent = 0;

            var trailingBlank = false;
            var leadingBlank = false;
            var leadingBreak = LineBreakState.None;
            var scalar = ScalarPool.Shared.Rent();

            lineBreaksBuffer.Clear();

            scalar.Start = mark;
            var end = mark;
            // skip '|' or '>'
            Advance(1);

            if (currentCode is (byte)'+' or (byte)'-')
            {
                chomping = currentCode == (byte)'+' ? 1 : -1;
                Advance(1);
                if (YamlCodes.IsNumber(currentCode))
                {
                    if (currentCode == (byte)'0')
                    {
                        throw new YamlTokenizerException(in mark,
                            "While scanning a block scalar, found an indentation indicator equal to 0");
                    }

                    increment = YamlCodes.AsHex(currentCode);
                    Advance(1);
                }
            }
            else if (YamlCodes.IsNumber(currentCode))
            {
                if (currentCode == (byte)'0')
                {
                    throw new YamlTokenizerException(in mark,
                        "While scanning a block scalar, found an indentation indicator equal to 0");
                }
                increment = YamlCodes.AsHex(currentCode);
                Advance(1);

                if (currentCode is (byte)'+' or (byte)'-')
                {
                    chomping = currentCode == (byte)'+' ? 1 : -1;
                    Advance(1);
                }
            }

            // Eat whitespaces and comments to the end of the line.
            while (YamlCodes.IsBlank(currentCode))
            {
                Advance(1);
            }

            if (currentCode == YamlCodes.Comment)
            {
                while (!reader.End && !YamlCodes.IsLineBreak(currentCode))
                {
                    Advance(1);
                }
            }

            // Check if we are at the end of the line.
            if (!reader.End && !YamlCodes.IsLineBreak(currentCode))
            {
                throw new YamlTokenizerException(in mark,
                    "While scanning a block scalar, did not find expected commnet or line break");
            }

            if (YamlCodes.IsLineBreak(currentCode))
            {
                ConsumeLineBreaks();
            }

            if (increment > 0)
            {
                blockIndent = indent >= 0 ? indent + increment : increment;
            }

            // Scan the leading line breaks and determine the indentation level if needed.
            ConsumeBlockScalarBreaks(ref blockIndent, ref lineBreaksBuffer, ref end);

            while (mark.Col == blockIndent)
            {
                // We are at the beginning of a non-empty line.
                trailingBlank = YamlCodes.IsBlank(currentCode);
                if (!literal &&
                    leadingBreak != LineBreakState.None &&
                    !leadingBlank &&
                    !trailingBlank)
                {
                    if (lineBreaksBuffer.Length <= 0)
                    {
                        scalar.Write(YamlCodes.Space);
                    }
                }
                else
                {
                    scalar.Write(leadingBreak);
                }

                scalar.Write(lineBreaksBuffer.AsSpan());
                leadingBlank = YamlCodes.IsBlank(currentCode);
                lineBreaksBuffer.Clear();

                var lineStart = mark.Position;
                while (!reader.End && !YamlCodes.IsLineBreak(currentCode))
                {
                    scalar.Write(currentCode);
                    Advance(1);
                }
                // break on EOF
                if (reader.End)
                {
                    if (mark.Position > lineStart) end = mark;
                    // treat EOF as LF for chomping
                    leadingBreak = LineBreakState.Lf;
                    break;
                }

                leadingBreak = ConsumeLineBreaks();
                // Eat the following indentation spaces and line breaks.
                ConsumeBlockScalarBreaks(ref blockIndent, ref lineBreaksBuffer, ref end);
            }

            // Chomp the tail.
            if (chomping != -1)
            {
                scalar.Write(leadingBreak);
            }
            if (chomping == 1)
            {
                scalar.Write(lineBreaksBuffer.AsSpan());
            }

            var tokenType = literal ? TokenType.LiteralScalar : TokenType.FoldedScalar;
            scalar.End = end;
            tokens.Enqueue(new Token(tokenType, scalar));
        }

        void ConsumeBlockScalarBreaks(ref int blockIndent, ref ExpandBuffer<byte> blockLineBreaks, ref Marker end)
        {
            var maxIndent = 0;
            end = mark;
            while (true)
            {
                // Bulk-skip indentation spaces, capped at blockIndent. The outer `while`
                // keeps the original semantics across segment boundaries.
                while ((blockIndent == 0 || mark.Col < blockIndent) &&
                       currentCode == YamlCodes.Space)
                {
                    var window = reader.UnreadSpan;
#if NET8_0_OR_GREATER
                    var nonSpace = window.IndexOfAnyExcept(YamlCodes.Space);
                    var spaceRun = nonSpace < 0 ? window.Length : nonSpace;
#else
                    var spaceRun = 0;
                    while (spaceRun < window.Length && window[spaceRun] == YamlCodes.Space)
                    {
                        spaceRun++;
                    }
#endif
                    if (blockIndent != 0)
                    {
                        var allowed = blockIndent - mark.Col;
                        if (spaceRun > allowed)
                        {
                            spaceRun = allowed;
                        }
                    }
                    AdvanceWithinLine(spaceRun);
                }

                if (mark.Col > maxIndent)
                {
                    maxIndent = mark.Col;
                }

                // Check for a tab character messing the indentation.
                if ((blockIndent == 0 || mark.Col < blockIndent) && currentCode == YamlCodes.Tab)
                {
                    throw new YamlTokenizerException(in mark,
                        "while scanning a block scalar, found a tab character where an indentation space is expected");
                }

                if (!YamlCodes.IsLineBreak(currentCode))
                {
                    break;
                }

                switch (ConsumeLineBreaks())
                {
                    case LineBreakState.Lf:
                        blockLineBreaks.Add(YamlCodes.Lf);
                        break;
                    case LineBreakState.CrLf:
                        blockLineBreaks.Add(YamlCodes.Cr);
                        blockLineBreaks.Add(YamlCodes.Lf);
                        break;
                    case LineBreakState.Cr:
                        blockLineBreaks.Add(YamlCodes.Cr);
                        break;
                }
                end = mark;
            }

            if (blockIndent == 0)
            {
                blockIndent = maxIndent;
                if (blockIndent < indent + 1)
                {
                    blockIndent = indent + 1;
                }
                else if (blockIndent < 1)
                {
                    blockIndent = 1;
                }
            }
        }

        void ConsumeFlowScaler(bool singleQuote)
        {
            SaveSimpleKeyCandidate();
            simpleKeyAllowed = false;

            var leadingBreak = default(LineBreakState);
            var trailingBreak = default(LineBreakState);
            var isLeadingBlanks = false;
            var scalar = ScalarPool.Shared.Rent();

            Span<byte> whitespaceBuffer = stackalloc byte[32];
            var whitespaceLength = 0;

            scalar.Start = mark;
            // Eat the left quote
            Advance(1);

            while (true)
            {
                if (mark.Col == 0 &&
                    (reader.IsNext(YamlCodes.StreamStart) ||
                     reader.IsNext(YamlCodes.DocStart)) &&
                    !TryPeek(3, out _))
                {
                    throw new YamlTokenizerException(mark,
                        "while scanning a quoted scalar, found unexpected document indicator");
                }

                if (reader.End)
                {
                    throw new YamlTokenizerException(mark,
                        "while scanning a quoted scalar, found unexpected end of stream");
                }

                isLeadingBlanks = false;

                // Consume non-blank characters
                while (!reader.End && !YamlCodes.IsEmpty(currentCode))
                {
                    switch (currentCode)
                    {
                        // Check for an escaped single quote
                        case YamlCodes.SingleQuote when TryPeek(1, out var nextCode) &&
                                                        nextCode == YamlCodes.SingleQuote && singleQuote:
                            scalar.Write((byte)'\'');
                            Advance(2);
                            break;
                        // Check for the right quote.
                        case YamlCodes.SingleQuote when singleQuote:
                        case YamlCodes.DoubleQuote when !singleQuote:
                            goto LOOPEND;
                        // Check for an escaped line break.
                        case (byte)'\\' when !singleQuote &&
                                             TryPeek(1, out var nextCode) &&
                                             YamlCodes.IsLineBreak(nextCode):
                            Advance(1);
                            ConsumeLineBreaks();
                            isLeadingBlanks = true;
                            break;
                        // Check for an escape sequence.
                        case (byte)'\\' when !singleQuote:
                            var codeLength = 0;
                            TryPeek(1, out var escaped);
                            switch (escaped)
                            {
                                case (byte)'0':
                                    scalar.Write((byte)'\0');
                                    break;
                                case (byte)'a':
                                    scalar.Write((byte)'\a');
                                    break;
                                case (byte)'b':
                                    scalar.Write((byte)'\b');
                                    break;
                                case (byte)'t':
                                case (byte)'\t':
                                    scalar.Write((byte)'\t');
                                    break;
                                case (byte)'n':
                                    scalar.Write((byte)'\n');
                                    break;
                                case (byte)'v':
                                    scalar.Write((byte)'\v');
                                    break;
                                case (byte)'f':
                                    scalar.Write((byte)'\f');
                                    break;
                                case (byte)'r':
                                    scalar.Write((byte)'\r');
                                    break;
                                case (byte)'e':
                                    scalar.Write(0x1b);
                                    break;
                                case (byte)' ':
                                    scalar.Write((byte)' ');
                                    break;
                                case (byte)'"':
                                    scalar.Write((byte)'"');
                                    break;
                                case (byte)'/':
                                    scalar.Write((byte)'/');
                                    break;
                                case (byte)'\'':
                                    scalar.Write((byte)'\'');
                                    break;
                                case (byte)'\\':
                                    scalar.Write((byte)'\\');
                                    break;
                                // NEL (#x85)
                                case (byte)'N':
                                    scalar.WriteUnicodeCodepoint(0x85);
                                    break;
                                // #xA0
                                case (byte)'_':
                                    scalar.WriteUnicodeCodepoint(0xA0);
                                    break;
                                // LS (#x2028)
                                case (byte)'L':
                                    scalar.WriteUnicodeCodepoint(0x2028);
                                    break;
                                // PS (#x2029)
                                case (byte)'P':
                                    scalar.WriteUnicodeCodepoint(0x2029);
                                    break;
                                case (byte)'x':
                                    codeLength = 2;
                                    break;
                                case (byte)'u':
                                    codeLength = 4;
                                    break;
                                case (byte)'U':
                                    codeLength = 8;
                                    break;
                                default:
                                    throw new YamlTokenizerException(mark,
                                        "while parsing a quoted scalar, found unknown escape character");
                            }

                            Advance(2);
                            // Consume an arbitrary escape code.
                            if (codeLength > 0)
                            {
                                var codepoint = 0;
                                for (var i = 0; i < codeLength; i++)
                                {
                                    if (TryPeek(i, out var hex) && YamlCodes.IsHex(hex))
                                    {
                                        codepoint = (codepoint << 4) + YamlCodes.AsHex(hex);
                                    }
                                    else
                                    {
                                        ThrowExpectHexException(mark);
                                    }
                                }

                                if (codeLength == 4  )
                                {
                                    if(char.IsHighSurrogate((char)codepoint))
                                    {
                                        if (TryPeek(4, out var nextCode) && nextCode=='\\' &&
                                            TryPeek(5, out var nextNextCode) && nextNextCode == 'u')
                                        {
                                            // Consume the high surrogate.
                                            Advance(6);
                                            if (TryPeek(2, out nextCode) && YamlCodes.IsHex(nextCode) &&
                                                TryPeek(3, out  nextNextCode) && YamlCodes.IsHex(nextNextCode))
                                            {
                                                var lowSurrogate = 0;
                                                for (var i = 0; i < 4; i++)
                                                {
                                                    if (TryPeek(i, out var hex) && YamlCodes.IsHex(hex))
                                                    {
                                                        lowSurrogate = (lowSurrogate << 4) + YamlCodes.AsHex(hex);
                                                    }
                                                    else
                                                    {
                                                        ThrowExpectHexException(mark);
                                                    }
                                                }
                                                if (char.IsLowSurrogate((char)lowSurrogate))
                                                {
                                                    codepoint = char.ConvertToUtf32((char)codepoint, (char)lowSurrogate);
                                                }
                                                else
                                                {
                                                    scalar.WriteUnicodeCodepoint(codepoint);
                                                    codepoint = lowSurrogate;
                                                }
                                            }
                                            else
                                            {
                                                ThrowExpectHexException(mark);
                                            }
                                        }
                                    }
                                }

                                scalar.WriteUnicodeCodepoint(codepoint);
                            }

                            Advance(codeLength);
                            break;
                        default:
                            scalar.Write(currentCode);
                            Advance(1);

                            // Bulk-copy the contiguous run of ordinary characters that
                            // follows, stopping at the next quote/escape/blank/line break.
                            var window = reader.UnreadSpan;
                            if (window.Length > 0)
                            {
                                var stop = window.IndexOfAny(singleQuote
                                    ? Statics.FlowScalarStopSingle
                                    : Statics.FlowScalarStopDouble);
                                var runLength = stop < 0 ? window.Length : stop;
                                if (runLength > 0)
                                {
                                    scalar.Write(window[..runLength]);
                                    AdvanceWithinLine(runLength);
                                }
                            }
                            break;
                    }

                    static void ThrowExpectHexException(Marker mark)
                    {
                        throw new YamlTokenizerException(mark,
                            "While parsing a quoted scalar, did not find expected hexadecimal number");
                    }
                }

                // Consume blank characters.
                while (YamlCodes.IsBlank(currentCode) || YamlCodes.IsLineBreak(currentCode))
                {
                    if (YamlCodes.IsBlank(currentCode))
                    {
                        // Consume a space or a tab character.
                        if (!isLeadingBlanks)
                        {
                            if (whitespaceBuffer.Length <= whitespaceLength)
                            {
                                whitespaceBuffer = new byte[whitespaceBuffer.Length * 2];
                            }
                            whitespaceBuffer[whitespaceLength++] = currentCode;
                        }
                        Advance(1);
                    }
                    else
                    {
                        // Check if it is a first line break.
                        if (isLeadingBlanks)
                        {
                            trailingBreak = ConsumeLineBreaks();
                            scalar.Write(trailingBreak);
                        }
                        else
                        {
                            whitespaceLength = 0;
                            leadingBreak = ConsumeLineBreaks();
                            isLeadingBlanks = true;
                        }
                    }
                }

                // Join the whitespaces or fold line breaks.
                if (isLeadingBlanks)
                {
                    if (leadingBreak == LineBreakState.None)
                    {
                        scalar.Write(trailingBreak);
                        trailingBreak = LineBreakState.None;
                    }
                    else
                    {
                        if (trailingBreak == LineBreakState.None)
                        {
                            scalar.Write(YamlCodes.Space);
                        }
                        else
                        {
                            trailingBreak = LineBreakState.None;
                        }
                        leadingBreak = LineBreakState.None;
                    }
                }
                else
                {
                    scalar.Write(whitespaceBuffer[..whitespaceLength]);
                    whitespaceLength = 0;
                }
            }

        // Eat the right quote
        LOOPEND:
            Advance(1);
            simpleKeyAllowed = isLeadingBlanks;

            // From spec: To ensure JSON compatibility, if a key inside a flow mapping is JSON-like,
            // YAML allows the following value to be specified adjacent to the “:”.
            adjacentValueAllowedAt = mark.Position;

            scalar.End = mark;
            tokens.Enqueue(new Token(singleQuote
                ? TokenType.SingleQuotedScaler
                : TokenType.DoubleQuotedScaler,
                scalar));
        }

        void ConsumePlainScalar()
        {
            SaveSimpleKeyCandidate();
            simpleKeyAllowed = false;

            var currentIndent = indent + 1;
            var leadingBreak = default(LineBreakState);
            var trailingBreak = default(LineBreakState);
            var isLeadingBlanks = false;
            var scalar = ScalarPool.Shared.Rent();

            Span<byte> whitespaceBuffer = stackalloc byte[16];
            var whitespaceLength = 0;
            scalar.Start = mark;
            var end = mark;

            while (true)
            {
                // Check for a document indicator
                if (mark.Col == 0)
                {
                    if (currentCode == (byte)'-' && reader.IsNext(YamlCodes.StreamStart) && IsEmptyNext(YamlCodes.StreamStart.Length))
                    {
                        break;
                    }
                    if (currentCode == (byte)'.' && reader.IsNext(YamlCodes.DocStart) && IsEmptyNext(YamlCodes.DocStart.Length))
                    {
                        break;
                    }
                }
                if (currentCode == YamlCodes.Comment)
                {
                    break;
                }

                var runStart = mark.Position;
                while (!reader.End && !YamlCodes.IsEmpty(currentCode))
                {
                    if (currentCode == YamlCodes.MapValueIndent)
                    {
                        var hasNext = TryPeek(1, out var nextCode);
                        if (!hasNext ||
                            YamlCodes.IsEmpty(nextCode) ||
                            (flowLevel > 0 && YamlCodes.IsAnyFlowSymbol(nextCode)))
                        {
                            break;
                        }
                    }
                    else if (flowLevel > 0 && YamlCodes.IsAnyFlowSymbol(currentCode))
                    {
                        break;
                    }

                    if (isLeadingBlanks || whitespaceLength > 0)
                    {
                        if (isLeadingBlanks)
                        {
                            if (leadingBreak == LineBreakState.None)
                            {
                                scalar.Write(trailingBreak);
                                trailingBreak = LineBreakState.None;
                            }
                            else
                            {
                                if (trailingBreak == LineBreakState.None)
                                {
                                    scalar.Write(YamlCodes.Space);
                                }
                                else
                                {
                                    scalar.Write(trailingBreak);
                                    trailingBreak = LineBreakState.None;
                                }
                                leadingBreak = LineBreakState.None;
                            }
                            isLeadingBlanks = false;
                        }
                        else
                        {
                            scalar.Write(whitespaceBuffer[..whitespaceLength]);
                            whitespaceLength = 0;
                        }
                    }

                    scalar.Write(currentCode);
                    Advance(1);

                    // Bulk-copy the contiguous run of plain characters that follows.
                    // At this point any pending whitespace has been flushed, so the run
                    // can be written verbatim until the next terminating byte.
                    var window = reader.UnreadSpan;
                    if (window.Length > 0)
                    {
                        var stop = window.IndexOfAny(flowLevel > 0
                            ? Statics.PlainScalarStopFlow
                            : Statics.PlainScalarStopBlock);
                        var runLength = stop < 0 ? window.Length : stop;
                        if (runLength > 0)
                        {
                            scalar.Write(window[..runLength]);
                            AdvanceWithinLine(runLength);
                        }
                    }
                }

                if (mark.Position > runStart) end = mark;

                // is the end?
                if (!YamlCodes.IsEmpty(currentCode))
                {
                    break;
                }

                // whitespaces or line-breaks
                while (YamlCodes.IsEmpty(currentCode))
                {
                    // whitespaces
                    if (YamlCodes.IsBlank(currentCode))
                    {
                        if (isLeadingBlanks && mark.Col < currentIndent && currentCode == YamlCodes.Tab)
                        {
                            throw new YamlTokenizerException(mark, "While scanning a plain scaler, found a tab");
                        }
                        if (!isLeadingBlanks)
                        {
                            // If the buffer on the stack is insufficient, it is decompressed.
                            // This is probably a very rare case.
                            if (whitespaceLength >= whitespaceBuffer.Length)
                            {
                                whitespaceBuffer = new byte[whitespaceBuffer.Length * 2];
                            }
                            whitespaceBuffer[whitespaceLength++] = currentCode;
                        }
                        Advance(1);
                    }
                    // line-break
                    else
                    {
                        // Check if it is a first line break
                        if (isLeadingBlanks)
                        {
                            trailingBreak = ConsumeLineBreaks();
                        }
                        else
                        {
                            leadingBreak = ConsumeLineBreaks();
                            isLeadingBlanks = true;
                            whitespaceLength = 0;
                        }
                    }
                }

                // check indentation level
                if (flowLevel == 0 && mark.Col < currentIndent)
                {
                    break;
                }
            }

            simpleKeyAllowed = isLeadingBlanks;
            scalar.End = end;
            tokens.Enqueue(new Token(TokenType.PlainScalar, scalar));
        }

        void SkipToNextToken()
        {
            while (true)
            {
                switch (currentCode)
                {
                    case YamlCodes.Space:
                    {
                        Advance(1);
                        // Bulk-skip the run of consecutive spaces that follows.
                        var window = reader.UnreadSpan;
#if NET8_0_OR_GREATER
                        var nonSpace = window.IndexOfAnyExcept(YamlCodes.Space);
                        var spaceRun = nonSpace < 0 ? window.Length : nonSpace;
#else
                        var spaceRun = 0;
                        while (spaceRun < window.Length && window[spaceRun] == YamlCodes.Space)
                        {
                            spaceRun++;
                        }
#endif
                        if (spaceRun > 0)
                        {
                            AdvanceWithinLine(spaceRun);
                        }
                        break;
                    }
                    case YamlCodes.Tab when flowLevel > 0 || !simpleKeyAllowed:
                        Advance(1);
                        break;
                    case YamlCodes.Lf:
                    case YamlCodes.Cr:
                        ConsumeLineBreaks();
                        if (flowLevel == 0) simpleKeyAllowed = true;
                        break;
                    case YamlCodes.Comment:
                    {
                        // Bulk-skip the comment body up to the next line break.
                        var window = reader.UnreadSpan;
                        var lineBreakIndex = window.IndexOfAny(YamlCodes.Lf, YamlCodes.Cr);
                        var commentLength = lineBreakIndex < 0 ? window.Length : lineBreakIndex;
                        if (commentLength > 0)
                        {
                            AdvanceWithinLine(commentLength);
                        }
                        // Fall back to per-byte advance across segment boundaries.
                        while (!reader.End && !YamlCodes.IsLineBreak(currentCode))
                        {
                            Advance(1);
                        }
                        break;
                    }
                    case 0xEF:
                        if (!ConsumeBom()) return;
                        break;
                    default:
                        return;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void Advance(int offset)
        {
            for (var i = 0; i < offset; i++)
            {
                mark.Position += 1;
                if (currentCode == YamlCodes.Lf)
                {
                    mark.Line += 1;
                    mark.Col = 0;
                }
                else
                {
                    mark.Col += 1;
                }
                reader.Advance(1);
                reader.TryPeek(out currentCode);
            }
        }

        // Bulk-advance over `offset` bytes that are guaranteed to contain no line break.
        // Equivalent to Advance(offset) for that case, but skips the per-byte loop and
        // line/column bookkeeping (only the column advances).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void AdvanceWithinLine(int offset)
        {
            mark.Position += offset;
            mark.Col += offset;
            reader.Advance(offset);
            reader.TryPeek(out currentCode);
        }

        LineBreakState ConsumeLineBreaks()
        {
            if (reader.End)
                return LineBreakState.None;

            switch (currentCode)
            {
                case YamlCodes.Cr:
                    if (TryPeek(1, out var secondCode) && secondCode == YamlCodes.Lf)
                    {
                        Advance(2);
                        return LineBreakState.CrLf;
                    }
                    Advance(1);
                    mark.Line += 1;
                    mark.Col = 0;
                    return LineBreakState.Cr;
                case YamlCodes.Lf:
                    Advance(1);
                    return LineBreakState.Lf;
            }
            return LineBreakState.None;
        }

        void StaleSimpleKeyCandidates()
        {
            for (var i = 0; i < simpleKeyCandidates.Length; i++)
            {
                ref var simpleKey = ref simpleKeyCandidates[i];
                // A flow mapping key may continue on the next line, unless it is a required key
                // (flow content not indented past the parent block), which still has to raise an error.
                if (simpleKey.Possible &&
                    ((simpleKey.Start.Line < mark.Line && (!simpleKey.InFlowMapping || simpleKey.Required)) ||
                     simpleKey.Start.Position + 1024 < mark.Position))
                {
                    if (simpleKey.Required)
                    {
                        throw new YamlTokenizerException(mark, "Simple key expect ':'");
                    }
                    simpleKey.Possible = false;
                }
            }
        }

        void SaveSimpleKeyCandidate()
        {
            if (!simpleKeyAllowed)
            {
                return;
            }

            ref var last = ref simpleKeyCandidates[^1];
            if (last is { Possible: true, Required: true })
            {
                throw new YamlTokenizerException(mark, "Simple key expected");
            }

            simpleKeyCandidates[^1] = new SimpleKeyState
            {
                Start = mark,
                Possible = true,
                Required = flowLevel > 0 && indent == mark.Col,
                TokenNumber = tokensParsed + tokens.Count,
                InFlowMapping = last.InFlowMapping
            };
        }

        void RemoveSimpleKeyCandidate()
        {
            ref var last = ref simpleKeyCandidates[^1];
            if (last is { Possible: true, Required: true })
            {
                throw new YamlTokenizerException(mark, "Simple key expected");
            }
            last.Possible = false;
        }

        void RollIndent(int colTo, in Token nextToken, int insertNumber = -1)
        {
            if (flowLevel > 0 || indent >= colTo)
            {
                return;
            }

            indents.Add(indent);
            indent = colTo;
            if (insertNumber >= 0)
            {
                tokens.Insert(insertNumber - tokensParsed, nextToken);
            }
            else
            {
                tokens.Enqueue(nextToken);
            }
        }

        void UnrollIndent(int col)
        {
            if (flowLevel > 0)
            {
                return;
            }
            while (indent > col)
            {
                tokens.Enqueue(new Token(TokenType.BlockEnd));
                indent = indents.Pop();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void IncreaseFlowLevel(bool mapping)
        {
            simpleKeyCandidates.Add(new SimpleKeyState { InFlowMapping = mapping });
            flowLevel++;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void DecreaseFlowLevel()
        {
            if (flowLevel <= 0) return;
            flowLevel--;
            simpleKeyCandidates.Pop();
        }

        readonly bool IsEmptyNext(int offset)
        {
            if (reader.End || reader.Remaining <= offset)
                return true;

            // If offset doesn't fall inside current segment move to next until we find correct one
            if (reader.CurrentSpanIndex + offset <= reader.CurrentSpan.Length - 1)
            {
                var nextCode = reader.CurrentSpan[reader.CurrentSpanIndex + offset];
                return YamlCodes.IsEmpty(nextCode);
            }

            var remainingOffset = offset;
            var nextPosition = reader.Position;
            ReadOnlyMemory<byte> currentMemory;

            while (reader.Sequence.TryGet(ref nextPosition, out currentMemory, advance: true))
            {
                // Skip empty segment
                if (currentMemory.Length > 0)
                {
                    if (remainingOffset >= currentMemory.Length)
                    {
                        // Subtract current non consumed data
                        remainingOffset -= currentMemory.Length;
                    }
                    else
                    {
                        break;
                    }
                }
            }
            return YamlCodes.IsEmpty(currentMemory.Span[remainingOffset]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        readonly bool TryPeek(long offset, out byte value)
        {
            // If we've got data and offset is not out of bounds
            if (reader.End || reader.Remaining <= offset)
            {
                value = default;
                return false;
            }

            // If offset doesn't fall inside current segment move to next until we find correct one
            if (reader.CurrentSpanIndex + offset <= reader.CurrentSpan.Length - 1)
            {
                value = reader.CurrentSpan[reader.CurrentSpanIndex + (int)offset];
                return true;
            }

            var remainingOffset = offset;
            var nextPosition = reader.Position;
            ReadOnlyMemory<byte> currentMemory;

            while (reader.Sequence.TryGet(ref nextPosition, out currentMemory, advance: true))
            {
                // Skip empty segment
                if (currentMemory.Length > 0)
                {
                    if (remainingOffset >= currentMemory.Length)
                    {
                        // Subtract current non consumed data
                        remainingOffset -= currentMemory.Length;
                    }
                    else
                    {
                        break;
                    }
                }
            }

            value = currentMemory.Span[(int)remainingOffset];
            return true;
        }
    }
}

