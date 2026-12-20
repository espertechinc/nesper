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
        [Ignore("Not implemented yet")]
        public void DocumentsCompileCacheAndDependencyCheck()
        {
            var root = CheckoutRoot();
            var terms = new[] {
                "Cache", "Enabled", "Directory", "Dependencies", "EPDeployException", "Java Esper"
            };

            var pages = Directory.GetFiles(Path.Combine(root, "docs"), "*.md", SearchOption.AllDirectories);
            Assert.That(
                pages.Where(
                    page => {
                        var text = File.ReadAllText(page);
                        return terms.All(_ => text.Contains(_, StringComparison.Ordinal));
                    }),
                Is.Not.Empty,
                "no page under docs/ names " + string.Join(", ", terms));

            var changelog = File.ReadAllText(Path.Combine(root, "CHANGELOG"));
            Assert.That(changelog, Does.Contain("compile cache").IgnoreCase);
            Assert.That(changelog, Does.Contain("dependency").IgnoreCase);
        }
    }
}
