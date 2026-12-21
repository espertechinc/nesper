using System;
using System.IO;
using System.Linq;

using NUnit.Framework;

namespace com.espertech.esper.compiler
{
    /// <summary>
    /// The compile cache, the dependency record and the deploy refusal are NEsper additions, so the product
    /// documentation has to describe them.
    /// </summary>
    [TestFixture]
    public class TestProductDocumentation
    {
        private static string CheckoutRoot()
        {
            var directory = new DirectoryInfo(Path.GetDirectoryName(typeof(TestProductDocumentation).Assembly.Location));
            while (directory != null && !File.Exists(Path.Combine(directory.FullName, "NEsperAll.sln"))) {
                directory = directory.Parent;
            }

            Assert.That(directory, Is.Not.Null, "the checkout was not found");
            return directory.FullName;
        }

        [Test]
        public void DocumentsCompileCacheAndDependencyCheck()
        {
            var root = CheckoutRoot();
            var terms = new[] {
                "Cache", "Enabled", "Directory", "Dependencies", "EPDeployException", "Java Esper"
            };

            var pages = Directory.GetFiles(Path.Combine(root, "docs"), "*.md", SearchOption.AllDirectories);
            var candidates = pages
                .Select(File.ReadAllText)
                .Where(text => terms.All(_ => text.Contains(_, StringComparison.Ordinal)))
                .ToList();
            Assert.That(candidates, Is.Not.Empty, "no page under docs/ names " + string.Join(", ", terms));

            // the cache in the XML configuration, beside the cache in code
            Assert.That(
                candidates.Where(_ => _.Contains("<cache", StringComparison.Ordinal) && _.Contains("Cache.Directory", StringComparison.Ordinal)),
                Is.Not.Empty,
                "no page shows the cache configured both in code and in XML");

            var page = candidates.FirstOrDefault(
                text => text.Contains("<cache", StringComparison.Ordinal) &&
                        text.Contains("CompileQuery", StringComparison.Ordinal));
            Assert.That(page, Is.Not.Null, "no page says what CompileQuery does with the cache");

            var sentences = System.Text.RegularExpressions.Regex.Split(page, @"(?<=[.!?])\s+|\r?\n\r?\n");

            Assert.That(
                sentences.Where(
                    _ => _.Contains("CompileQuery", StringComparison.Ordinal) &&
                         _.Contains("never", StringComparison.OrdinalIgnoreCase) &&
                         _.Contains("cache", StringComparison.OrdinalIgnoreCase)),
                Is.Not.Empty,
                "the page does not say fire-and-forget queries are never served from or stored in the cache");

            Assert.That(page, Does.Contain("grow").IgnoreCase, "the page does not say how far the directory can grow");
            Assert.That(
                page,
                Does.Match("(?i)(delete|clear|remove)[^.]*(director|content)").Or.Match("(?i)(director|content)[^.]*(delete|clear|remove)"),
                "the page does not say how to clear the directory");
            Assert.That(page, Does.Contain("upgrade").IgnoreCase, "the page does not mention a NEsper upgrade");
            Assert.That(
                page,
                Does.Match(@"(?i)(faster|speed-?up|times? (as )?(fast|quick)|\d+\s?(ms|milliseconds|%))"),
                "the page does not say what speed-up a served compile gives");

            var identitySentences = sentences.Where(_ => _.Contains("identities", StringComparison.Ordinal)).ToList();
            Assert.That(identitySentences, Is.Not.Empty, "the page does not describe the identities memo");
            Assert.That(
                string.Join(" ", identitySentences),
                Does.Match("(?i)every assembly"),
                "the page does not say the memo covers every assembly a served compile checks");
            Assert.That(
                identitySentences.Where(
                    _ => System.Text.RegularExpressions.Regex.IsMatch(
                        _,
                        @"(?i)(only|just)[^.]*NEsper|NEsper's own( assemblies)?\b(?![^.]*\b(and|also|every|other)\b)")),
                Is.Empty,
                "a sentence limits the identities memo to NEsper's own assemblies");

            var changelog = File.ReadAllText(Path.Combine(root, "CHANGELOG"));
            Assert.That(changelog, Does.Contain("compile cache").IgnoreCase);
            Assert.That(changelog, Does.Contain("dependency").IgnoreCase);
        }
    }
}
