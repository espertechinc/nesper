///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace com.espertech.esper.testsupport.database
{
    /// <summary>
    /// Checks that the test user can connect to the test database and that the test schema is present.
    /// </summary>
    internal static class TestDatabaseProbe
    {
        internal const string StartCommand = "docker compose -f tst/db/docker-compose.yml up -d";

        private const string RecreateHint =
            "If the container is already running without the schema, recreate it: " +
            "docker compose -f tst/db/docker-compose.yml down -v, then up -d";

        internal static readonly IReadOnlyList<string> RequiredTables = new[] {
            "mytesttable",
            "mytesttable_large",
            "mytestupsert"
        };

        // One real check per test process, shared by every database test.
        private static readonly Lazy<TestDatabaseCheckResult> CachedResult =
            new Lazy<TestDatabaseCheckResult>(
                () => Check(TestDatabaseSettings.FromEnvironment(), new NpgsqlTestDatabaseConnector()),
                LazyThreadSafetyMode.ExecutionAndPublication);

        internal static TestDatabaseCheckResult Current => CachedResult.Value;

        internal static TestDatabaseCheckResult Check(
            TestDatabaseSettings settings,
            ITestDatabaseConnector connector)
        {
            try {
                var found = connector.FindTables(settings, RequiredTables);
                var missing = RequiredTables.Where(table => !found.Contains(table)).ToList();
                if (missing.Count == 0) {
                    return TestDatabaseCheckResult.Available;
                }

                var reason = "test schema is missing table(s) " + string.Join(", ", missing);
                return TestDatabaseCheckResult.Unavailable(
                    Describe(settings, reason) + Environment.NewLine + RecreateHint);
            }
            catch (Exception e) {
                return TestDatabaseCheckResult.Unavailable(Describe(settings, "cannot connect: " + e.Message));
            }
        }

        private static string Describe(
            TestDatabaseSettings settings,
            string reason)
        {
            return $"PostgreSQL test database is not available at {settings.Host}:{settings.Port} " +
                   $"(database '{settings.Database}', user '{settings.User}'): {reason}" +
                   Environment.NewLine +
                   "Start it with: " + StartCommand;
        }
    }
} // end of namespace
