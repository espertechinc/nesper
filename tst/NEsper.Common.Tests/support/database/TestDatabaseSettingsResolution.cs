///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;

using NUnit.Framework;

namespace com.espertech.esper.testsupport.database
{
    [TestFixture]
    [NonParallelizable]
    public class TestDatabaseSettingsResolution
    {
        private static readonly string[] Variables = {
            "ESPER_SQL_HOST",
            "ESPER_SQL_DBNAME",
            "ESPER_SQL_DBASE",
            "ESPER_SQL_USER",
            "ESPER_SQL_PASSWORD"
        };

        // Runs the action with exactly the given variables set, then restores the previous values.
        private static void WithEnvironment(
            IDictionary<string, string> values,
            Action action)
        {
            var saved = new Dictionary<string, string>();
            foreach (var name in Variables) {
                saved[name] = Environment.GetEnvironmentVariable(name);
            }

            try {
                foreach (var name in Variables) {
                    Environment.SetEnvironmentVariable(name, values.TryGetValue(name, out var value) ? value : null);
                }

                action();
            }
            finally {
                foreach (var entry in saved) {
                    Environment.SetEnvironmentVariable(entry.Key, entry.Value);
                }
            }
        }

        private static void AssertSettings(
            TestDatabaseSettings settings,
            string host,
            int port,
            string database,
            string user,
            string password)
        {
            Assert.That(settings.Host, Is.EqualTo(host));
            Assert.That(settings.Port, Is.EqualTo(port));
            Assert.That(settings.Database, Is.EqualTo(database));
            Assert.That(settings.User, Is.EqualTo(user));
            Assert.That(settings.Password, Is.EqualTo(password));
        }

        [Test]
        public void DefaultsWhenNothingIsSet()
        {
            WithEnvironment(
                new Dictionary<string, string>(),
                () => AssertSettings(
                    TestDatabaseSettings.FromEnvironment(),
                    "localhost", 5432, "esper", "esper", "3sp3rP@ssw0rd"));
        }

        [Test]
        public void EnvironmentOverridesAndDbNameWins()
        {
            WithEnvironment(
                new Dictionary<string, string> {
                    { "ESPER_SQL_HOST", "host-a" },
                    { "ESPER_SQL_DBNAME", "name-a" },
                    { "ESPER_SQL_DBASE", "base-a" },
                    { "ESPER_SQL_USER", "user-a" },
                    { "ESPER_SQL_PASSWORD", "password-a" }
                },
                () => AssertSettings(
                    TestDatabaseSettings.FromEnvironment(),
                    "host-a", 5432, "name-a", "user-a", "password-a"));
        }

        [TestCase("ESPER_SQL_DBASE")]
        [TestCase("ESPER_SQL_DBNAME")]
        public void EitherDatabaseVariableAloneIsUsed(string variable)
        {
            WithEnvironment(
                new Dictionary<string, string> { { variable, "only-one" } },
                () => Assert.That(TestDatabaseSettings.FromEnvironment().Database, Is.EqualTo("only-one")));
        }

        [Test]
        public void ConstructorKeepsEveryValue()
        {
            AssertSettings(new TestDatabaseSettings("h", 1234, "d", "u", "p"), "h", 1234, "d", "u", "p");
        }
    }
} // end of namespace
