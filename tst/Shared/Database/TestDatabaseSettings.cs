///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;

namespace com.espertech.esper.testsupport.database
{
    /// <summary>
    /// Connection settings of the PostgreSQL test database. The defaults match tst/db/docker-compose.yml.
    /// </summary>
    internal sealed class TestDatabaseSettings
    {
        internal const int DefaultPort = 5432;

        internal TestDatabaseSettings(
            string host,
            int port,
            string database,
            string user,
            string password)
        {
            Host = host;
            Port = port;
            Database = database;
            User = user;
            Password = password;
        }

        internal string Host { get; }

        internal int Port { get; }

        internal string Database { get; }

        internal string User { get; }

        internal string Password { get; }

        internal static TestDatabaseSettings FromEnvironment()
        {
            return new TestDatabaseSettings(
                Read("ESPER_SQL_HOST") ?? "localhost",
                DefaultPort,
                Read("ESPER_SQL_DBNAME") ?? Read("ESPER_SQL_DBASE") ?? "esper",
                Read("ESPER_SQL_USER") ?? "esper",
                Read("ESPER_SQL_PASSWORD") ?? "3sp3rP@ssw0rd");
        }

        private static string Read(string name)
        {
            return Environment.GetEnvironmentVariable(name);
        }
    }
} // end of namespace
