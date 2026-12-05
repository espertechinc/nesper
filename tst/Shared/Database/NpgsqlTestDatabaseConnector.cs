///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System.Collections.Generic;
using System.Linq;

using Npgsql;

namespace com.espertech.esper.testsupport.database
{
    internal sealed class NpgsqlTestDatabaseConnector : ITestDatabaseConnector
    {
        private const string SchemaQuery =
            "select table_name from information_schema.tables " +
            "where table_schema = current_schema() and table_name = any(@names)";

        public IReadOnlyCollection<string> FindTables(
            TestDatabaseSettings settings,
            IReadOnlyCollection<string> tableNames)
        {
            var builder = new NpgsqlConnectionStringBuilder {
                Host = settings.Host,
                Port = settings.Port,
                Database = settings.Database,
                Username = settings.User,
                Password = settings.Password,
                Timeout = 5,
                Pooling = false
            };

            using var connection = new NpgsqlConnection(builder.ConnectionString);
            connection.Open();

            using var command = connection.CreateCommand();
            command.CommandText = SchemaQuery;
            command.Parameters.AddWithValue("names", tableNames.ToArray());

            var found = new List<string>();
            using var reader = command.ExecuteReader();
            while (reader.Read()) {
                found.Add(reader.GetString(0));
            }

            return found;
        }
    }
} // end of namespace
