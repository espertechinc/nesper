///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System.Diagnostics;

using NUnit.Framework;

namespace com.espertech.esper.testsupport.database
{
    [TestFixture]
    public class TestDatabaseRealConnection
    {
        private static readonly string[] ExpectedTables = { "mytesttable", "mytesttable_large", "mytestupsert" };

        [Test]
        [RequiresDatabase]
        [Category("DatabaseTest")]
        [Category("IntegrationTest")]
        public void ConnectorFindsTheTestSchema()
        {
            var found = new NpgsqlTestDatabaseConnector().FindTables(
                TestDatabaseSettings.FromEnvironment(),
                TestDatabaseProbe.RequiredTables);

            Assert.That(found, Is.EquivalentTo(ExpectedTables));
        }

        [Test]
        [RequiresDatabase]
        [Category("DatabaseTest")]
        [Category("IntegrationTest")]
        public void ConnectorReturnsOnlyExistingTables()
        {
            var found = new NpgsqlTestDatabaseConnector().FindTables(
                TestDatabaseSettings.FromEnvironment(),
                new[] { "mytesttable", "mytesttable_large", "mytestupsert", "no_such_table_for_probe" });

            Assert.That(found, Is.EquivalentTo(ExpectedTables));
        }

        [Test]
        [RequiresDatabase]
        [Category("DatabaseTest")]
        [Category("IntegrationTest")]
        public void CurrentResultIsCachedAndAvailable()
        {
            var first = TestDatabaseProbe.Current;
            var second = TestDatabaseProbe.Current;

            Assert.That(second, Is.SameAs(first));
            Assert.That(first.IsAvailable, Is.True);
        }

        [Test]
        [RequiresDatabase]
        [Category("DatabaseTest")]
        [Category("IntegrationTest")]
        public void UnknownDatabaseIsReportedAsUnavailable()
        {
            var real = TestDatabaseSettings.FromEnvironment();
            var settings = new TestDatabaseSettings(
                real.Host, real.Port, "no_such_database_for_probe", real.User, real.Password);

            var result = TestDatabaseProbe.Check(settings, new NpgsqlTestDatabaseConnector());

            Assert.That(result.IsAvailable, Is.False);
            Assert.That(result.Message, Does.Contain("cannot connect:"));
            Assert.That(result.Message, Does.Contain("Start it with: " + TestDatabaseProbe.StartCommand));
            Assert.That(result.Message, Does.Not.Contain(real.Password));
        }

        [Test]
        [Category("IntegrationTest")]
        public void ClosedPortFailsQuickly()
        {
            var real = TestDatabaseSettings.FromEnvironment();
            var settings = new TestDatabaseSettings("localhost", 1, real.Database, real.User, real.Password);

            var watch = Stopwatch.StartNew();
            var result = TestDatabaseProbe.Check(settings, new NpgsqlTestDatabaseConnector());
            watch.Stop();

            Assert.That(watch.Elapsed.TotalSeconds, Is.LessThan(10));
            Assert.That(result.IsAvailable, Is.False);
            var firstLine = result.Message.Split('\n')[0];
            Assert.That(firstLine, Does.Contain("localhost:1 "));
            Assert.That(firstLine, Does.Contain("cannot connect:"));
            Assert.That(result.Message, Does.Contain("Start it with: " + TestDatabaseProbe.StartCommand));
        }
    }
} // end of namespace
