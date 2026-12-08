using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using VYaml.Parser;

namespace VYaml.Tests.TestSuite
{
    /// <summary>
    /// Runs the official yaml-test-suite (<c>data</c> branch, checked out as a git submodule)
    /// against <see cref="YamlParser"/>, comparing emitted parse events with the expected
    /// <c>test.event</c> stream.
    /// </summary>
    /// <see href="https://github.com/yaml/yaml-test-suite" />
    [TestFixture]
    public class YamlTestSuiteTest
    {
        public static IEnumerable<TestCaseData> EventCases(bool includeErrors)
        {
            var root = TryFindSuiteRoot();
            if (root is null)
            {
                yield return new TestCaseData((YamlTestSuiteCase?)null)
                    .SetName("yaml-test-suite submodule not checked out")
                    .Ignore("yaml-test-suite submodule is not checked out. Run: git submodule update --init");
                yield break;
            }

            foreach (var testCase in YamlTestSuiteCase.LoadAll(root))
            {
                if (!includeErrors && testCase.IsError)
                {
                    continue;
                }

                var data = new TestCaseData(testCase).SetName($"{testCase.Id}: {testCase.Label}");
                if (YamlTestSuiteSkipList.Skipped.TryGetValue(testCase.Id, out var reason))
                {
                    data.Ignore(reason);
                }
                yield return data;
            }
        }

        [TestCaseSource(nameof(EventCases), new object[] { true })]
        public void Conformance(YamlTestSuiteCase? testCase)
        {
            if (testCase is null)
            {
                return; // placeholder case (submodule missing) is ignored above.
            }

            if (testCase.IsError)
            {
                AssertParseError(testCase);
            }
            else
            {
                AssertParseEvents(testCase);
            }
        }

        /// <summary>
        /// Checks the marks of each scalar and alias token against its source text. Other events, including an empty
        /// scalar, have no marks.
        /// </summary>
        [TestCaseSource(nameof(EventCases), new object[] { false })]
        public void EventMarks(YamlTestSuiteCase? testCase)
        {
            if (testCase is null)
            {
                return;
            }

            var source = testCase.Yaml;
            var parser = YamlParser.FromBytes(source);
            var index = -1;
            var previousStart = 0;
            while (parser.Read())
            {
                index++;
                var hasScalarToken = parser.CurrentEventType == ParseEventType.Scalar && parser.TryGetScalarAsSpan(out _);
                if (!hasScalarToken && parser.CurrentEventType != ParseEventType.Alias)
                {
                    continue;
                }

                var type = MapEventType(parser.CurrentEventType);
                var start = parser.CurrentEventStart;
                var end = parser.CurrentEventEnd;
                var at = $"[{index}] {type} at {start} to {end}";

                Assert.That(start.Position, Is.InRange(previousStart, source.Length), at);
                Assert.That(end.Position, Is.InRange(start.Position + 1, source.Length), at);
                AssertLineAndColumn(source, start, at);
                AssertLineAndColumn(source, end, at);

                var text = source.AsSpan(start.Position, end.Position - start.Position);
                if (parser.CurrentEventType == ParseEventType.Alias)
                {
                    parser.TryGetCurrentAnchor(out var anchor);
                    Assert.That(Encoding.UTF8.GetString(text), Is.EqualTo("*" + anchor!.Name), at);
                }
                else
                {
                    var shown = $"{at}: `{Encoding.UTF8.GetString(text)}`";
                    switch (text[0])
                    {
                        case (byte)'"' or (byte)'\'':
                            Assert.That(text.Length >= 2 && text[^1] == text[0], Is.True, $"{shown}: a quoted scalar ends with its quote");
                            break;
                        case (byte)'|' or (byte)'>':
                            break;
                        default:
                            // A plain scalar on one line is its own value.
                            if (text.IndexOfAny((byte)'\n', (byte)'\r') < 0)
                            {
                                Assert.That(Encoding.UTF8.GetString(text), Is.EqualTo(parser.GetScalarAsString()), at);
                            }
                            break;
                    }
                }

                previousStart = start.Position;
            }
        }

        /// <summary>
        /// Checks the line and the column of a mark against its position. The tokenizer counts a column for each byte and
        /// no column for a byte order mark, so a source with a byte order mark is not checked.
        /// </summary>
        static void AssertLineAndColumn(byte[] source, Marker mark, string at)
        {
            if (source.AsSpan().IndexOf("\uFEFF"u8) >= 0)
            {
                return;
            }

            var before = source.AsSpan(0, mark.Position);
            var line = 1;
            var lineStart = 0;
            for (var i = 0; i < before.Length; i++)
            {
                if (before[i] == (byte)'\r' && i + 1 < before.Length && before[i + 1] == (byte)'\n')
                {
                    i++;
                }
                else if (before[i] is not ((byte)'\r' or (byte)'\n'))
                {
                    continue;
                }

                line++;
                lineStart = i + 1;
            }
            var column = before.Length - lineStart;
            Assert.That((mark.Line, mark.Col), Is.EqualTo((line, column)), $"{at}: the line and column of {mark}");
        }

        static void AssertParseEvents(YamlTestSuiteCase testCase)
        {
            var parser = YamlParser.FromBytes(testCase.Yaml);
            var index = 0;
            foreach (var expected in testCase.ExpectedEvents)
            {
                if (!parser.Read())
                {
                    Assert.Fail($"[{index}] expected {expected} but the stream ended");
                }

                var actualType = MapEventType(parser.CurrentEventType);
                if (actualType != expected.Type)
                {
                    Assert.Fail($"[{index}] expected event {expected.Type} ({expected}) but was {actualType}");
                }

                if (expected.Type == "=VAL")
                {
                    var actualValue = parser.GetScalarAsString() ?? string.Empty;
                    if (actualValue != expected.Value)
                    {
                        Assert.Fail($"[{index}] scalar value mismatch\n" +
                                    $"  expected: {Quote(expected.Value)}\n" +
                                    $"  but was:  {Quote(actualValue)}");
                    }
                }

                if (expected.Anchor != null)
                {
                    parser.TryGetCurrentAnchor(out var anchor);
                    var actualAnchor = anchor?.Name;
                    if (actualAnchor != expected.Anchor)
                    {
                        Assert.Fail($"[{index}] anchor mismatch for {expected.Type}\n" +
                                    $"  expected: &{expected.Anchor}\n" +
                                    $"  but was:  {(actualAnchor is null ? "<none>" : "&" + actualAnchor)}");
                    }
                }

                index++;
            }

            if (parser.Read())
            {
                Assert.Fail($"[{index}] unexpected extra event {MapEventType(parser.CurrentEventType)} " +
                            $"`{parser.GetScalarAsString()}`");
            }
        }

        static void AssertParseError(YamlTestSuiteCase testCase)
        {
            Assert.That(() =>
            {
                var parser = YamlParser.FromBytes(testCase.Yaml);
                while (parser.Read())
                {
                }
            }, Throws.InstanceOf<Exception>(), $"Expected a parse error for {testCase.Id}, but parsing succeeded");
        }

        static string MapEventType(ParseEventType type) => type switch
        {
            ParseEventType.StreamStart => "+STR",
            ParseEventType.StreamEnd => "-STR",
            ParseEventType.DocumentStart => "+DOC",
            ParseEventType.DocumentEnd => "-DOC",
            ParseEventType.MappingStart => "+MAP",
            ParseEventType.MappingEnd => "-MAP",
            ParseEventType.SequenceStart => "+SEQ",
            ParseEventType.SequenceEnd => "-SEQ",
            ParseEventType.Scalar => "=VAL",
            ParseEventType.Alias => "=ALI",
            _ => type.ToString(),
        };

        static string Quote(string? s) => "\"" + (s ?? string.Empty).Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\t", "\\t") + "\"";

        static string? TryFindSuiteRoot()
        {
            // Walk up from the test assembly location looking for the submodule directory.
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "yaml-test-suite");
                if (Directory.Exists(candidate) && Directory.EnumerateDirectories(candidate).Any())
                {
                    // sanity check: a known test exists
                    if (Directory.Exists(Path.Combine(candidate, "229Q")))
                    {
                        return candidate;
                    }
                }
                dir = dir.Parent;
            }
            return null;
        }
    }
}
