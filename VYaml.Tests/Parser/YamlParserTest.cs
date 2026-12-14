using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using NUnit.Framework;
using VYaml.Parser;

namespace VYaml.Tests.Parser
{
    [TestFixture]
    public class YamlParserTest
    {
        [Test]
        public void AnchorsAreNotSharedBetweenDocuments()
        {
            var parser = CreateParser(new[]
            {
                "--- &a foo",
                "--- *a",
            });

            var thrown = false;
            try
            {
                while (parser.Read() && parser.CurrentEventType != ParseEventType.StreamEnd)
                {
                }
            }
            catch (YamlParserException)
            {
                thrown = true;
            }
            Assert.That(thrown, Is.True);
        }

        [Test]
        public void IsNullScalar()
        {
            var parser = CreateParser(new []
            {
                "- null",
                "- ",
                "- ~",
                "- not null",
            });

            parser.SkipAfter(ParseEventType.DocumentStart);
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.SequenceStart));
            parser.Read();
            Assert.That(parser.IsNullScalar(), Is.True);
            parser.Read();
            Assert.That(parser.IsNullScalar(), Is.True);
            parser.Read();
            Assert.That(parser.IsNullScalar(), Is.True);
            parser.Read();
            Assert.That(parser.IsNullScalar(), Is.False);
            parser.Read();
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.SequenceEnd));
        }

        [Test]
        public void SkipCurrentNode()
        {
            var parser = CreateParser(new []
            {
                "a: 1",
                "b: { ba: 2 }",
                "c: { ca: [100, 200, 300] }",
                "d: { da: [100, 200, 300], db: 100 }",
                "e: { ea: [{eaa: 100}, 200, 300], db: {} }",
                "f: [{ fa: 100, fb: [100, 200, 300] }]",
            });

            parser.SkipAfter(ParseEventType.MappingStart);
            Assert.That(parser.GetScalarAsString(), Is.EqualTo("a"));

            parser.Read();
            parser.SkipCurrentNode();
            Assert.That(parser.GetScalarAsString(), Is.EqualTo("b"));

            parser.Read();
            parser.SkipCurrentNode();
            Assert.That(parser.GetScalarAsString(), Is.EqualTo("c"));

            parser.Read();
            parser.SkipCurrentNode();
            Assert.That(parser.GetScalarAsString(), Is.EqualTo("d"));

            parser.Read();
            parser.SkipCurrentNode();
            Assert.That(parser.GetScalarAsString(), Is.EqualTo("e"));

            parser.Read();
            parser.SkipCurrentNode();
            Assert.That(parser.GetScalarAsString(), Is.EqualTo("f"));

            parser.Read();
            parser.SkipCurrentNode();
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.MappingEnd));
        }

        [Test]
        public void Tag_BlockMapping()
        {
            var parser = CreateParser(new []
            {
                "!tag1",
                "a: 100",
                "b: 200",
            });

            parser.SkipAfter(ParseEventType.DocumentStart);
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.MappingStart));
            Assert.That(parser.TryGetCurrentTag(out var tag), Is.True);
            Assert.That(tag.ToString(), Is.EqualTo("!tag1"));
        }

        [Test]
        public void UnityFormat()
        {
            var parser = CreateParser(new []
            {
                "%YAML 1.1",
                "%TAG !u! tag:unity3d.com,2011:",
                "--- !u!29 &1",
                "OcclusionCullingSettings:",
                "  m_ObjectHideFlags: 0",
                "  serializedVersion: 2",
                "  m_OcclusionBakeSettings:",
                "    smallestOccluder: 5",
                "    smallestHole: 0.25",
                "    backfaceThreshold: 100",
                "  m_SceneGUID: 00000000000000000000000000000000",
                "  m_OcclusionCullingData: {fileID: 0}",
                "--- !u!104 &2",
                "RenderSettings:",
                "  m_ObjectHideFlags: 0",
                "  serializedVersion: 9",
                "--- !u!4 &62555683 stripped",
                "Transform:",
                "  m_CorrespondingSourceObject: {fileID: 180319434217191821, guid: 0f48f06ff1ceb490892217c1fb56ad67,",
                "    type: 3}",
                "  m_PrefabInstance: {fileID: 62555682}",
                "  m_PrefabAsset: {fileID: 0}",
                "--- !u!4 &65300469 stripped",
                "Transform:",
                "  m_CorrespondingSourceObject: {fileID: 180319434217191821, guid: 89d43c10426ce4d61b44a4261ce6e27d,",
                "    type: 3}",
                "  m_PrefabInstance: {fileID: 65300468}",
                "  m_PrefabAsset: {fileID: 0}",
                "--- !u!1001 &91330633",
                "PrefabInstance:",
                "  m_ObjectHideFlags: 0",
                "  serializedVersion: 2",
                "  m_Modification:",
                "    serializedVersion: 2",
            });

            parser.SkipAfter(ParseEventType.StreamStart);

            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.DocumentStart));
            parser.Read();
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.MappingStart));
            parser.Read();
            Assert.That(parser.ReadScalarAsString(), Is.EqualTo("OcclusionCullingSettings"));
            parser.SkipCurrentNode();
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.MappingEnd));
            parser.Read();
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.DocumentEnd));
            parser.Read();

            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.DocumentStart));
            parser.Read();
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.MappingStart));
            parser.Read();
            Assert.That(parser.ReadScalarAsString(), Is.EqualTo("RenderSettings"));
            parser.SkipCurrentNode();
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.MappingEnd));
            parser.Read();
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.DocumentEnd));
            parser.Read();

            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.DocumentStart));
            parser.Read();
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.MappingStart));
            parser.Read();
            Assert.That(parser.ReadScalarAsString(), Is.EqualTo("Transform"));
            parser.SkipCurrentNode();
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.MappingEnd));
            parser.Read();
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.DocumentEnd));
            parser.Read();

            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.DocumentStart));
            parser.Read();
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.MappingStart));
            parser.Read();
            Assert.That(parser.ReadScalarAsString(), Is.EqualTo("Transform"));
            parser.SkipCurrentNode();
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.MappingEnd));
            parser.Read();
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.DocumentEnd));
            parser.Read();

            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.DocumentStart));
            parser.Read();
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.MappingStart));
            parser.Read();
            Assert.That(parser.ReadScalarAsString(), Is.EqualTo("PrefabInstance"));
            parser.SkipCurrentNode();
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.MappingEnd));
            parser.Read();
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.DocumentEnd));
            parser.Read();

            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.StreamEnd));
            Assert.That(parser.Read(), Is.False);
        }

        [Test]
        public void EmptyElementInSequence()
        {
            var parser = CreateParser(new []
            {
                "keywords:",
                "- ",
                "- _RIDE_ON",
                "- _COME_ON",
            });

            parser.SkipAfter(ParseEventType.DocumentStart);
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.MappingStart));
            parser.Read();
            Assert.That(parser.ReadScalarAsString(), Is.EqualTo("keywords"));
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.SequenceStart));
            parser.Read();
            Assert.That(parser.IsNullScalar(), Is.True);
            parser.Read();
            Assert.That(parser.ReadScalarAsString(), Is.EqualTo("_RIDE_ON"));
            Assert.That(parser.ReadScalarAsString(), Is.EqualTo("_COME_ON"));
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.SequenceEnd));
            parser.Read();
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.MappingEnd));
            parser.Read();
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.DocumentEnd));
        }

        [Test]
        public void QuotedNumberMustNotBeAnInteger()
        {
            YamlParser parser = CreateParser(new [] {
                "- '012345'",
                "- 012345",
            });

            parser.SkipAfter(ParseEventType.SequenceStart);
            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.Scalar));
            Assert.That(parser.TryReadScalarAsInt32(out _), Is.EqualTo(false));
            Assert.That(parser.ReadScalarAsString(), Is.EqualTo("012345"));

            Assert.That(parser.CurrentEventType, Is.EqualTo(ParseEventType.Scalar));
            Assert.That(parser.TryReadScalarAsInt32(out int value), Is.EqualTo(true));
            Assert.That(value, Is.EqualTo(012345));
        }

        [Test]
        [TestCase("[", "]")]
        [TestCase("{a: ", "}")]
        public void MaxDepth_Default(string open, string close)
        {
            var depth = YamlParser.DefaultMaxDepth;
            ReadToEnd(Nest(open, close, depth));

            var ex = Assert.Throws<YamlParserException>(() => ReadToEnd(Nest(open, close, depth + 1)));
            Assert.That(ex!.Message, Does.Contain("depth"));
        }

        [Test]
        public void MaxDepth_BlockStyle()
        {
            var sb = new StringBuilder();
            for (var i = 0; i < 10; i++)
            {
                sb.Append(' ', i * 2).Append("a:\n");
            }
            Assert.Throws<YamlParserException>(() => ReadToEnd(sb.ToString(), maxDepth: 9));
            ReadToEnd(sb.ToString(), maxDepth: 10);
        }

        [Test]
        public void MaxDepth_Custom()
        {
            ReadToEnd(Nest("[", "]", 1000), maxDepth: 1000);
            Assert.Throws<ArgumentOutOfRangeException>(() => ReadToEnd("a", maxDepth: 0));
        }

        [Test]
        public void MaxDepth_CountsSiblingsIndependently()
        {
            // Depth decreases on collection end, and resets per document.
            var yaml = string.Join(", ", Enumerable.Repeat(Nest("[", "]", 60), 100));
            ReadToEnd($"[{yaml}]\n---\n" + Nest("[", "]", 64));
        }

        [Test]
        public void MaxDepth_DeepFlowInputFailsFast()
        {
            // Without a depth limit, tokenizing this used to take O(n^2) time.
            var stopwatch = Stopwatch.StartNew();
            Assert.Throws<YamlParserException>(() => ReadToEnd(Nest("[", "]", 200_000)));
            Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
        }

        [Test]
        [TestCase("{\"foo\"\n: \"bar\"}", new[] { "foo", "bar" })]
        [TestCase("{ \"multi\n  line\": value }", new[] { "multi line", "value" })]
        [TestCase("{ multi\n  line: value }", new[] { "multi line", "value" })]
        [TestCase("k: {\n k\n :\n v\n }", new[] { "k", "k", "v" })]
        [TestCase("{ \"foo\"\n  :bar }", new[] { "foo", "bar" })]
        [TestCase("{ \"foo\" # comment\n  :bar }", new[] { "foo", "bar" })]
        public void FlowMappingImplicitKeySpanningLines(string yaml, string[] expectedScalars)
        {
            // Inside a flow mapping, an implicit key and its ':' may be on different lines,
            // and after a JSON-like key the value may still be adjacent to the ':'.
            CreateParser(yaml, out var parser);
            var scalars = new List<string?>();
            while (parser.Read())
            {
                if (parser.CurrentEventType == ParseEventType.Scalar)
                {
                    scalars.Add(parser.GetScalarAsString());
                }
            }
            Assert.That(scalars, Is.EqualTo(expectedScalars));
        }

        [Test]
        [TestCase("[ key\n  : value ]")]
        [TestCase("[ \"key\"\n  :value ]")]
        public void FlowSequencePairKeyMustNotSpanLines(string yaml)
        {
            // A single pair inside a flow sequence is still restricted to one line.
            Assert.Throws<YamlParserException>(() => ReadToEnd(yaml));
        }

        [Test]
        [TestCase("[ : value ]", new[] { "+MAP", "", "value", "-MAP" })]
        [TestCase("[: value]", new[] { "+MAP", "", "value", "-MAP" })]
        [TestCase("[ ? : value ]", new[] { "+MAP", "", "value", "-MAP" })]
        [TestCase("[ ? , a ]", new[] { "+MAP", "", "", "-MAP", "a" })]
        [TestCase("[ ? ]", new[] { "+MAP", "", "", "-MAP" })]
        [TestCase("[ {a: b}:c ]", new[] { "+MAP", "+MAP", "a", "b", "-MAP", "c", "-MAP" })]
        [TestCase("[ [a]:b, c ]", new[] { "+MAP", "+SEQ", "a", "-SEQ", "b", "-MAP", "c" })]
        public void FlowSequenceSinglePairEntries(string yaml, string[] expected)
        {
            // Single pairs inside a flow sequence may have an empty key, and a flow collection key
            // may be followed by its value right after the ':'.
            CreateParser(yaml, out var parser);
            parser.SkipAfter(ParseEventType.SequenceStart);
            var events = new List<string>();
            var depth = 0;
            while (parser.CurrentEventType != ParseEventType.SequenceEnd || depth > 0)
            {
                switch (parser.CurrentEventType)
                {
                    case ParseEventType.MappingStart: events.Add("+MAP"); break;
                    case ParseEventType.MappingEnd: events.Add("-MAP"); break;
                    case ParseEventType.SequenceStart: events.Add("+SEQ"); depth++; break;
                    case ParseEventType.SequenceEnd: events.Add("-SEQ"); depth--; break;
                    default: events.Add(parser.GetScalarAsString() ?? ""); break;
                }
                parser.Read();
            }
            Assert.That(events, Is.EqualTo(expected));
        }

        static void ReadToEnd(string yaml, int? maxDepth = null)
        {
            CreateParser(yaml, out var parser);
            if (maxDepth is { } d) parser.MaxDepth = d;
            while (parser.Read()) { }
        }

        static string Nest(string open, string close, int depth)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < depth; i++) sb.Append(open);
            sb.Append('1');
            for (var i = 0; i < depth; i++) sb.Append(close);
            return sb.ToString();
        }

        static YamlParser CreateParser(IEnumerable<string> lines)
        {
            var yaml = string.Join("\n", lines);
            var sequence = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(yaml));
            return new YamlParser(sequence);
        }

        static void CreateParser(string yaml, out YamlParser x)
        {
            var sequence = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(yaml));
            x = new YamlParser(sequence);
        }
    }
}