///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Linq;

using NUnit.Framework;

namespace com.espertech.esper.testsupport.database
{
    [TestFixture]
    public class TestDatabaseProbeCheck
    {
        private const string StartLine = "Start it with: docker compose -f tst/db/docker-compose.yml up -d";

        private const string RecreateLine =
            "If the container is already running without the schema, recreate it: " +
            "docker compose -f tst/db/docker-compose.yml down -v, then up -d";

        private const string FirstLinePrefix =
            "PostgreSQL test database is not available at h1:6543 (database 'd1', user 'u1'): ";

        private static TestDatabaseSettings Settings()
        {
            return new TestDatabaseSettings("h1", 6543, "d1", "u1", "secret");
        }

        private static string[] Lines(string message)
        {
            return message.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        }

        [Test]
        public void AllTablesPresentIsAvailable()
        {
            var fake = new FakeTestDatabaseConnector("mytesttable", "mytesttable_large", "mytestupsert");

            var result = TestDatabaseProbe.Check(Settings(), fake);

            Assert.That(result.IsAvailable, Is.True);
            Assert.That(result.Message, Is.Null);
            Assert.That(fake.CalledSettings, Has.Count.EqualTo(1));
            var settings = fake.CalledSettings[0];
            Assert.That(settings.Host, Is.EqualTo("h1"));
            Assert.That(settings.Port, Is.EqualTo(6543));
            Assert.That(settings.Database, Is.EqualTo("d1"));
            Assert.That(settings.User, Is.EqualTo("u1"));
            Assert.That(settings.Password, Is.EqualTo("secret"));
            Assert.That(
                fake.CalledTableNames[0],
                Is.EquivalentTo(new[] { "mytesttable", "mytesttable_large", "mytestupsert" }));
        }

        [Test]
        public void ConstantsMatchTheTestDatabase()
        {
            Assert.That(
                TestDatabaseProbe.RequiredTables,
                Is.EqualTo(new[] { "mytesttable", "mytesttable_large", "mytestupsert" }));
            Assert.That(TestDatabaseProbe.StartCommand, Is.EqualTo("docker compose -f tst/db/docker-compose.yml up -d"));
            Assert.That(TestDatabaseSettings.DefaultPort, Is.EqualTo(5432));
        }

        [Test]
        public void ConnectionFailureNamesServerAndStartCommand()
        {
            var fake = new FakeTestDatabaseConnector(new Exception("boom"));

            var result = TestDatabaseProbe.Check(Settings(), fake);

            Assert.That(result.IsAvailable, Is.False);
            Assert.That(Lines(result.Message), Is.EqualTo(new[] { FirstLinePrefix + "cannot connect: boom", StartLine }));
            Assert.That(result.Message, Does.Not.Contain("secret"));
        }

        [Test]
        public void MissingTablesAreNamedWithRecreateHint()
        {
            var fake = new FakeTestDatabaseConnector("mytesttable_large");

            var result = TestDatabaseProbe.Check(Settings(), fake);

            Assert.That(result.IsAvailable, Is.False);
            Assert.That(
                Lines(result.Message),
                Is.EqualTo(new[] {
                    FirstLinePrefix + "test schema is missing table(s) mytesttable, mytestupsert",
                    StartLine,
                    RecreateLine
                }));
            Assert.That(result.Message, Does.Not.Contain("secret"));
        }

        [Test]
        public void EmptySchemaNamesEveryTableInOrder()
        {
            var fake = new FakeTestDatabaseConnector(new string[0]);

            var result = TestDatabaseProbe.Check(Settings(), fake);

            Assert.That(result.IsAvailable, Is.False);
            Assert.That(
                Lines(result.Message),
                Is.EqualTo(new[] {
                    FirstLinePrefix + "test schema is missing table(s) mytesttable, mytesttable_large, mytestupsert",
                    StartLine,
                    RecreateLine
                }));
            Assert.That(result.Message, Does.Not.Contain("secret"));
        }
    }
} // end of namespace
