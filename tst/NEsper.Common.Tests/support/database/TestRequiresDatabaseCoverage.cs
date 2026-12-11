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
using System.Reflection;

using com.espertech.esper.common.@internal.epl.historical.database.connection;

using NUnit.Framework;

namespace com.espertech.esper.testsupport.database
{
    [TestFixture]
    public class TestRequiresDatabaseCoverage
    {
        private const BindingFlags DeclaredMembers =
            BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        private static IEnumerable<Type> AllTypes()
        {
            return typeof(TestRequiresDatabaseCoverage).Assembly.GetTypes();
        }

        private static IEnumerable<MethodInfo> AllMethods()
        {
            return AllTypes().SelectMany(type => type.GetMethods(DeclaredMembers));
        }

        private static string NameOf(Type type) => type.FullName;

        private static string NameOf(MethodInfo method) => method.DeclaringType.FullName + "." + method.Name;

        private static bool IsDatabaseCategory(MemberInfo member)
        {
            return member.GetCustomAttributes<CategoryAttribute>(false).Any(c => c.Name == "DatabaseTest");
        }

        private static bool IsCovered(Type type) => type.IsDefined(typeof(RequiresDatabaseAttribute), true);

        [Test]
        public void EveryDatabaseCategoryIsCovered()
        {
            var uncoveredTypes = AllTypes()
                .Where(type => IsDatabaseCategory(type) && !IsCovered(type))
                .Select(NameOf);
            var uncoveredMethods = AllMethods()
                .Where(IsDatabaseCategory)
                .Where(method => !method.IsDefined(typeof(RequiresDatabaseAttribute), true) &&
                                 !IsCovered(method.DeclaringType))
                .Select(NameOf);

            Assert.That(uncoveredTypes.Concat(uncoveredMethods).ToList(), Is.Empty);
        }

        [Test]
        public void ConnectionFactoryFixtureRequiresDatabase()
        {
            Assert.That(
                typeof(TestDatabaseDmConnFactory).IsDefined(typeof(RequiresDatabaseAttribute), false),
                Is.True,
                NameOf(typeof(TestDatabaseDmConnFactory)));
        }

        [Test]
        public void OnlyDatabaseTestsCarryTheAttribute()
        {
            var carriers = AllTypes()
                .Where(type => type.IsDefined(typeof(RequiresDatabaseAttribute), false))
                .Select(NameOf)
                .Concat(
                    AllMethods()
                        .Where(method => method.IsDefined(typeof(RequiresDatabaseAttribute), false))
                        .Select(NameOf))
                .ToList();

            var real = typeof(TestDatabaseRealConnection).FullName + ".";
            var expected = new[] {
                NameOf(typeof(TestDatabaseDmConnFactory)),
                real + nameof(TestDatabaseRealConnection.ConnectorFindsTheTestSchema),
                real + nameof(TestDatabaseRealConnection.ConnectorReturnsOnlyExistingTables),
                real + nameof(TestDatabaseRealConnection.CurrentResultIsCachedAndAvailable),
                real + nameof(TestDatabaseRealConnection.UnknownDatabaseIsReportedAsUnavailable)
            };

            Assert.That(carriers, Is.EquivalentTo(expected));
        }
    }
} // end of namespace
