using System.Collections.Generic;
using System.Linq;
using System.Text;
using NUnit.Framework;
using VYaml.Parser;

namespace VYaml.Tests.Parser
{
    [TestFixture]
    public class CurrentEventMarkTest
    {
        [Test]
        public void PlainScalar()
        {
            // The mark of the tokenizer is behind the comment when the second scalar is read.
            Assert.That(Events("key: key   # comment\n"), Is.EqualTo(new[]
            {
                "Scalar 1:0 `key`",
                "Scalar 1:5 `key`",
            }));
        }

        [Test]
        public void PlainScalarOnSeveralLines()
        {
            Assert.That(Events("a: b\n  c   # comment\nd: e\n"), Is.EqualTo(new[]
            {
                "Scalar 1:0 `a`",
                "Scalar 1:3 `b\\n  c`",
                "Scalar 3:0 `d`",
                "Scalar 3:3 `e`",
            }));
        }

        [Test]
        public void QuotedScalar()
        {
            Assert.That(Events("a: \"x\\\"y\"\nb: 'it''s'\nc: \"multi\n  line\"\n"), Is.EqualTo(new[]
            {
                "Scalar 1:0 `a`",
                "Scalar 1:3 `\"x\\\"y\"`",
                "Scalar 2:0 `b`",
                "Scalar 2:3 `'it''s'`",
                "Scalar 3:0 `c`",
                "Scalar 3:3 `\"multi\\n  line\"`",
            }));
        }

        [Test]
        public void BlockScalar()
        {
            // A block scalar ends at the start of the line behind its last line break.
            Assert.That(Events("a: |\n  x\n\nb: >-\n  y\nc: |\n  z"), Is.EqualTo(new[]
            {
                "Scalar 1:0 `a`",
                "Scalar 1:3 `|\\n  x\\n\\n`",
                "Scalar 4:0 `b`",
                "Scalar 4:3 `>-\\n  y\\n`",
                "Scalar 6:0 `c`",
                "Scalar 6:3 `|\\n  z`",
            }));
        }

        [Test]
        public void CrLf()
        {
            Assert.That(Events("a: b\r\nc: |\r\n  x\r\nd: e\r\n"), Is.EqualTo(new[]
            {
                "Scalar 1:0 `a`",
                "Scalar 1:3 `b`",
                "Scalar 2:0 `c`",
                "Scalar 2:3 `|\\r\\n  x\\r\\n`",
                "Scalar 4:0 `d`",
                "Scalar 4:3 `e`",
            }));
        }

        [Test]
        public void StandaloneCr()
        {
            var parser = YamlParser.FromBytes("[a,\rb]"u8.ToArray());
            parser.SkipAfter(ParseEventType.SequenceStart);
            parser.Read();

            Assert.That(parser.GetScalarAsString(), Is.EqualTo("b"));
            var start = parser.CurrentEventStart;
            var end = parser.CurrentEventEnd;
            Assert.That((start.Position, start.Line, start.Col), Is.EqualTo((4, 2, 0)));
            Assert.That((end.Position, end.Line, end.Col), Is.EqualTo((5, 2, 1)));
        }

        [Test]
        public void BomAndUtf8ByteColumns()
        {
            var parser = YamlParser.FromBytes("\uFEFFé: b\n"u8.ToArray());
            parser.SkipAfter(ParseEventType.MappingStart);

            Assert.That(parser.GetScalarAsString(), Is.EqualTo("é"));
            var start = parser.CurrentEventStart;
            var end = parser.CurrentEventEnd;
            Assert.That((start.Position, start.Line, start.Col), Is.EqualTo((3, 1, 0)));
            Assert.That((end.Position, end.Line, end.Col), Is.EqualTo((5, 1, 2)));
        }

        [Test]
        public void FlowCollection()
        {
            Assert.That(Events("[a, \"b\", {c: d}]\n"), Is.EqualTo(new[]
            {
                "Scalar 1:1 `a`",
                "Scalar 1:4 `\"b\"`",
                "Scalar 1:10 `c`",
                "Scalar 1:13 `d`",
            }));
        }

        [Test]
        public void MappingInFlowSequence()
        {
            Assert.That(Events("[a: b, ? c : d]\n"), Is.EqualTo(new[]
            {
                "Scalar 1:1 `a`",
                "Scalar 1:4 `b`",
                "Scalar 1:9 `c`",
                "Scalar 1:13 `d`",
            }));
        }

        [Test]
        public void ManyTokensInFrontOfAColon()
        {
            // The tokens of a key wait in the queue of the tokenizer until its colon, so a long flow key makes the queue grow.
            var items = Enumerable.Range(0, 20).Select(i => $"v{i}").ToArray();
            var yaml = "[" + string.Join(", ", items) + "]: x\n";
            var expected = new List<string>();
            var col = 1;
            foreach (var item in items)
            {
                expected.Add($"Scalar 1:{col} `{item}`");
                col += item.Length + 2;
            }
            expected.Add($"Scalar 1:{yaml.Length - 2} `x`");

            Assert.That(Events(yaml), Is.EqualTo(expected));
        }

        [Test]
        public void AnchorAndTagAreNotPartOfTheNode()
        {
            Assert.That(Events("a: &x !!str v\nb: *x\nc: !!str &y\n  w\n&k d: e\n"), Is.EqualTo(new[]
            {
                "Scalar 1:0 `a`",
                "Scalar 1:12 `v`",
                "Scalar 2:0 `b`",
                "Alias 2:3 `*x`",
                "Scalar 3:0 `c`",
                "Scalar 4:2 `w`",
                "Scalar 5:3 `d`",
                "Scalar 5:6 `e`",
            }));
        }

        [Test]
        public void ExplicitEmptyAndNullScalars()
        {
            Assert.That(Events("a: ''\nb:\nc: !x\nd: &z\ne: null\nf: |-\n"), Is.EqualTo(new[]
            {
                "Scalar 1:0 `a`",
                "Scalar 1:3 `''`",
                "Scalar 2:0 `b`",
                "Scalar 3:0 `c`",
                "Scalar 4:0 `d`",
                "Scalar 5:0 `e`",
                "Scalar 5:3 `null`",
                "Scalar 6:0 `f`",
                "Scalar 6:3 `|-\\n`",
            }));
        }

        [Test]
        public void LookaheadCopy()
        {
            var parser = YamlParser.FromBytes(Encoding.UTF8.GetBytes("a: b\n"));
            parser.SkipAfter(ParseEventType.MappingStart);
            parser.Read();
            Assert.That(parser.GetScalarAsString(), Is.EqualTo("b"));

            var copy = new YamlParser(ref parser);
            try
            {
                Assert.That(copy.CurrentEventStart.Position, Is.EqualTo(3));
                Assert.That(copy.CurrentEventEnd.Position, Is.EqualTo(4));
            }
            finally
            {
                copy.ReturnPool();
            }
        }

        [Test]
        public void LookaheadCopyWithQueuedTokens()
        {
            // At the start of a flow key, the rest of the key is in the queue of the tokenizer, and the copy takes it with its marks.
            var parser = YamlParser.FromBytes(Encoding.UTF8.GetBytes("[a, \"b\"]: c\n"));
            parser.SkipAfter(ParseEventType.MappingStart);
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.SequenceStart));

            var copy = new YamlParser(ref parser);
            try
            {
                var seen = new List<string>();
                while (copy.Read() && copy.CurrentEventType != ParseEventType.MappingEnd)
                {
                    if (copy.CurrentEventType == ParseEventType.Scalar)
                    {
                        seen.Add($"{copy.CurrentEventStart.Col}-{copy.CurrentEventEnd.Col}");
                    }
                }
                Assert.That(seen, Is.EqualTo(new[] { "1-2", "4-7", "10-11" }));
            }
            finally
            {
                copy.ReturnPool();
            }
        }

        /// <summary>
        /// Shows the event type, starting line and column, and source slice for each scalar and alias token. Other events,
        /// including an empty scalar, have no marks.
        /// </summary>
        static string[] Events(string yaml)
        {
            var bytes = Encoding.UTF8.GetBytes(yaml);
            var parser = YamlParser.FromBytes(bytes);
            var result = new List<string>();
            while (parser.Read())
            {
                var hasScalarToken = parser.CurrentEventType == ParseEventType.Scalar && parser.TryGetScalarAsSpan(out _);
                if (!hasScalarToken && parser.CurrentEventType != ParseEventType.Alias)
                {
                    continue;
                }

                var start = parser.CurrentEventStart;
                var end = parser.CurrentEventEnd;
                var text = Encoding.UTF8.GetString(bytes, start.Position, end.Position - start.Position)
                    .Replace("\r", "\\r")
                    .Replace("\n", "\\n");
                result.Add($"{parser.CurrentEventType} {start.Line}:{start.Col} `{text}`");
            }
            return result.ToArray();
        }
    }
}
