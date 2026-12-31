///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.regression
{
    /// <summary>
    ///     Checks which tests the batches of the batch runner select. The batch file and the sources of the regression
    ///     runner are embedded in this assembly when it is built.
    /// </summary>
    [TestFixture]
    public class TestRegressionBatches
    {
        private const string BATCH_FILE = "test-batches.json";
        private const string SOURCE_PREFIX = "runner-source/";
        private const string FIXTURE_NAMESPACE = "com.espertech.esper.regressionrun.suite.multithread.";

        private static readonly string[] TestAttributes = { "Test", "TestCase", "TestCaseSource", "Theory" };

        [Test]
        public void MultithreadBatchSelectsExactlyTheMultithreadFixtures()
        {
            var testNames = RunnerTestNames();
            var fixtures = new[] {
                FIXTURE_NAMESPACE + "TestSuiteMultithread.",
                FIXTURE_NAMESPACE + "TestSuiteMultithreadWConfig."
            };
            foreach (var fixture in fixtures) {
                Assert.That(
                    testNames.Any(name => name.StartsWith(fixture, StringComparison.Ordinal)),
                    Is.True,
                    "no test found in " + fixture);
            }

            var expected = testNames
                .Where(name => fixtures.Any(fixture => name.StartsWith(fixture, StringComparison.Ordinal)))
                .ToList();
            Assert.That(expected, Does.Contain(fixtures[0] + "TestMultithreadedViewTimeWindowSceneTwo"));

            using var document = JsonDocument.Parse(ReadResource(BATCH_FILE));
            var batch = document.RootElement
                .GetProperty("batches")
                .EnumerateArray()
                .Single(entry => entry.GetProperty("name").GetString() == "Multithread");

            Assert.That(batch.GetProperty("enabled").GetBoolean(), Is.True, "enabled");
            Assert.That(batch.GetProperty("requiresDatabase").GetBoolean(), Is.True, "requiresDatabase");

            // only the plain word form of a filter is understood here
            var filter = batch.GetProperty("filter").GetString();
            Assert.That(
                Regex.IsMatch(filter, "^[A-Za-z0-9_.]+$"),
                Is.True,
                "cannot evaluate the filter: " + filter);

            var selected = testNames
                .Where(name => name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .ToList();

            Assert.That(
                selected,
                Is.EquivalentTo(expected),
                () => $"the filter '{filter}' selects {selected.Count} tests, expected {expected.Count}; " +
                      "selected: " + string.Join(", ", selected.Take(10)));
        }

        /// <summary>
        ///     Returns namespace, class and method of every test method in the sources of the regression runner.
        /// </summary>
        private static IList<string> RunnerTestNames()
        {
            var names = new List<string>();
            var sources = typeof(TestRegressionBatches).Assembly
                .GetManifestResourceNames()
                .Where(name => name.StartsWith(SOURCE_PREFIX, StringComparison.Ordinal));

            foreach (var source in sources) {
                var root = CSharpSyntaxTree.ParseText(ReadResource(source)).GetRoot();
                foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>()) {
                    var isTest = method.AttributeLists
                        .SelectMany(list => list.Attributes)
                        .Any(attribute => TestAttributes.Contains(attribute.Name.ToString().Split('.').Last()));
                    if (!isTest) {
                        continue;
                    }

                    var classes = method.Ancestors()
                        .OfType<TypeDeclarationSyntax>()
                        .Reverse()
                        .Select(type => type.Identifier.Text);
                    var namespaces = method.Ancestors()
                        .OfType<BaseNamespaceDeclarationSyntax>()
                        .Reverse()
                        .Select(declaration => declaration.Name.ToString());

                    names.Add(
                        string.Join(".", namespaces) + "." +
                        string.Join("+", classes) + "." +
                        method.Identifier.Text);
                }
            }

            return names;
        }

        private static string ReadResource(string name)
        {
            using var stream = typeof(TestRegressionBatches).Assembly.GetManifestResourceStream(name);
            Assert.That(stream, Is.Not.Null, "not embedded: " + name);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
} // end of namespace
