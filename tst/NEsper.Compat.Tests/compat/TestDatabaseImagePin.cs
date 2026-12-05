using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using NUnit.Framework;

namespace com.espertech.esper.compat
{
    /// <summary>
    /// Checks the checked-in test database configuration. It reads real files, so it is an
    /// integration test and only runs when asked for.
    /// </summary>
    [TestFixture]
    [Explicit("Reads the repository's configuration files; run by hand")]
    [Category("Integration")]
    public class TestDatabaseImagePin
    {
        private const string ComposePath = "tst/db/docker-compose.yml";
        private const string CiExamplePath = ".github-actions-example.yml";
        private const string DependabotPath = ".github/dependabot.yml";
        private const string DockerfilePath = "tst/db/Dockerfile";
        private const string StartCommand = "docker compose -f tst/db/docker-compose.yml up -d --wait";
        private const int MinimumMajor = 19;

        [Test]
        public void Compose_PinsOneMajorOnlyPostgresImage()
        {
            var images = ReadConfigLines(ComposePath)
                .Select(line => Regex.Match(line, @"^\s*image:\s*(\S+)"))
                .Where(match => match.Success)
                .Select(match => match.Groups[1].Value)
                .ToArray();

            Assert.That(images, Has.Length.EqualTo(1), "compose file must name exactly one image");

            var tag = Regex.Match(images[0], @"^postgres:(\d+)$");
            Assert.That(tag.Success, Is.True, "image must be a major-only postgres tag, found " + images[0]);
            Assert.That(int.Parse(tag.Groups[1].Value), Is.GreaterThanOrEqualTo(MinimumMajor));
        }

        [Test]
        public void CiExample_NamesNoPostgresImage()
        {
            var text = ReadText(CiExamplePath);

            Assert.That(Regex.IsMatch(text, @"image:\s*[""']?postgres"), Is.False, "CI example must not name a postgres image");
            Assert.That(Regex.IsMatch(text, @"postgres:\d"), Is.False, "CI example must not name a postgres tag");
        }

        [Test]
        public void CiExample_RegressionJobStartsDatabaseFromCompose()
        {
            var job = ReadJob(CiExamplePath, "regression-tests");

            var checkout = IndexOfMatch(job, @"uses:\s*actions/checkout@");
            var start = IndexOfMatch(job, Regex.Escape(StartCommand));

            Assert.That(checkout, Is.GreaterThanOrEqualTo(0), "regression job must check out the repository");
            Assert.That(start, Is.GreaterThan(checkout), "regression job must start the database from compose after checkout");
            Assert.That(IndexOfMatch(job, @"^\s*services:"), Is.EqualTo(-1), "regression job must not declare service containers");
            Assert.That(
                IndexOfMatch(job, @"^\s*runs-on:\s*ubuntu-latest\s*(#.*)?$"),
                Is.GreaterThanOrEqualTo(0),
                "regression job must run on a Linux runner");
        }

        [Test]
        public void Dockerfile_DoesNotExist()
        {
            Assert.That(File.Exists(FullPath(DockerfilePath)), Is.False, "the duplicate image choice must be removed");
        }

        [Test]
        public void Dependabot_WatchesComposeDirectory()
        {
            var lines = ReadConfigLines(DependabotPath);

            Assert.That(IndexOfMatch(lines, @"^version:\s*2\s*(#.*)?$"), Is.GreaterThanOrEqualTo(0), "version 2");
            Assert.That(
                IndexOfMatch(lines, @"package-ecosystem:\s*[""']?docker-compose[""']?\s*(#.*)?$"),
                Is.GreaterThanOrEqualTo(0),
                "docker-compose ecosystem");
            Assert.That(
                IndexOfMatch(lines, @"directory:\s*[""']?/tst/db/?[""']?\s*(#.*)?$"),
                Is.GreaterThanOrEqualTo(0),
                "directory of the compose file");
            Assert.That(IndexOfMatch(lines, @"^\s*schedule:"), Is.GreaterThanOrEqualTo(0), "schedule");
            Assert.That(IndexOfMatch(lines, @"^\s*interval:\s*\S+"), Is.GreaterThanOrEqualTo(0), "schedule interval");
        }

        [Test]
        public void Dependabot_DoesNotHoldBackNewMajors()
        {
            var lines = ReadConfigLines(DependabotPath);

            Assert.That(IndexOfMatch(lines, @"^\s*(-\s*)?ignore:"), Is.EqualTo(-1), "no ignore rules");
            Assert.That(IndexOfMatch(lines, @"^\s*(-\s*)?versioning-strategy:"), Is.EqualTo(-1), "no versioning strategy");
        }

        [Test]
        public void Compose_KeepsDataInNamedVolumeAboveMajorDirectory()
        {
            var lines = ReadConfigLines(ComposePath);

            Assert.That(
                IndexOfMatch(lines, @"^\s*-\s*[""']?pgdata:/var/lib/postgresql[""']?\s*$"),
                Is.GreaterThanOrEqualTo(0),
                "named volume mounted at /var/lib/postgresql");

            var topLevel = IndexOfMatch(lines, @"^volumes:\s*$");
            Assert.That(topLevel, Is.GreaterThanOrEqualTo(0), "top-level volumes section");
            Assert.That(
                lines.Skip(topLevel + 1)
                    .TakeWhile(line => line.StartsWith(" "))
                    .Any(line => Regex.IsMatch(line, @"^\s+pgdata:")),
                Is.True,
                "named volume must be declared at top level");

            Assert.That(IndexOfMatch(lines, "/var/lib/postgresql/data"), Is.EqualTo(-1), "no mount of the data directory");
            Assert.That(IndexOfMatch(lines, "PGDATA"), Is.EqualTo(-1), "PGDATA must not be set");
        }

        [Test]
        public void Compose_InitScriptMountPointsAtExistingFile()
        {
            var sources = ReadConfigLines(ComposePath)
                .Select(line => Regex.Match(line, @"^\s*-\s*[""']?([^:""'\s]+):/docker-entrypoint-initdb\.d/"))
                .Where(match => match.Success)
                .Select(match => match.Groups[1].Value)
                .ToArray();

            Assert.That(sources, Is.Not.Empty, "an init script must be mounted");
            foreach (var source in sources) {
                var path = Path.GetFullPath(Path.Combine(FullPath("tst/db"), source));
                Assert.That(File.Exists(path), Is.True, "init script source must be an existing file: " + source);
            }
        }

        [Test]
        public void Compose_HealthcheckConnectsOverTcp()
        {
            var checks = ReadConfigLines(ComposePath)
                .Where(line => Regex.IsMatch(line, @"^\s*test:"))
                .ToArray();

            Assert.That(checks, Has.Length.EqualTo(1), "compose file must have one healthcheck test");
            Assert.That(checks[0], Does.Contain("pg_isready"));
            Assert.That(checks[0], Does.Contain("-h 127.0.0.1"));
        }

        private static string FindRepositoryRoot()
        {
            var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
            while (directory != null && !File.Exists(Path.Combine(directory.FullName, "NEsperAll.sln"))) {
                directory = directory.Parent;
            }

            Assert.That(directory, Is.Not.Null, "repository root not found");
            return directory.FullName;
        }

        private static string FullPath(string relativePath)
        {
            return Path.Combine(FindRepositoryRoot(), relativePath);
        }

        private static string ReadText(string relativePath)
        {
            var path = FullPath(relativePath);
            Assert.That(File.Exists(path), Is.True, "missing file: " + relativePath);
            return File.ReadAllText(path);
        }

        /// <summary>The file's lines, without blank lines and whole-line comments.</summary>
        private static string[] ReadConfigLines(string relativePath)
        {
            return Regex.Split(ReadText(relativePath), "\r?\n")
                .Where(line => line.Trim().Length > 0 && !line.TrimStart().StartsWith("#"))
                .ToArray();
        }

        /// <summary>The lines of one workflow job, up to the next job or top-level key.</summary>
        private static string[] ReadJob(string relativePath, string jobName)
        {
            var lines = ReadConfigLines(relativePath);
            var start = IndexOfMatch(lines, @"^  " + Regex.Escape(jobName) + @":\s*$");
            Assert.That(start, Is.GreaterThanOrEqualTo(0), "missing job: " + jobName);

            return lines.Skip(start + 1)
                .TakeWhile(line => line.StartsWith("    "))
                .ToArray();
        }

        private static int IndexOfMatch(string[] lines, string pattern)
        {
            for (var index = 0; index < lines.Length; index++) {
                if (Regex.IsMatch(lines[index], pattern)) {
                    return index;
                }
            }

            return -1;
        }
    }
}
