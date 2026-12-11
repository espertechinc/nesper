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

using com.espertech.esper.regressionrun.suite.context;
using com.espertech.esper.regressionrun.suite.epl;
using com.espertech.esper.regressionrun.suite.multithread;

using NUnit.Framework;
using NUnit.Framework.Interfaces;

namespace com.espertech.esper.testsupport.database
{
    // The name puts this fixture in the EPL-Database batch. It connects to nothing.
    [TestFixture]
    public class TestEPLDatabaseRequiresAttributeCoverage
    {
        private const BindingFlags DeclaredMembers =
            BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        private static readonly Type[] SuiteClasses = {
            typeof(TestSuiteEPLDatabase),
            typeof(TestSuiteEPLDatabaseWConfig)
        };

        private static readonly Type[] NestedFixtures = {
            typeof(TestSuiteEPLDatabase.TestEPLDatabase2StreamOuterJoin),
            typeof(TestSuiteEPLDatabase.TestEPLDatabaseJoin),
            typeof(TestSuiteEPLDatabase.TestEPLDatabaseJoinPerfWithCache),
            typeof(TestSuiteEPLDatabase.TestEPLDatabase3StreamOuterJoin),
            typeof(TestSuiteEPLDatabase.TestEPLDatabaseHintHook),
            typeof(TestSuiteEPLDatabase.TestEPLDatabaseJoinOptions),
            typeof(TestSuiteEPLDatabase.TestEPLDatabaseNoJoinIterate)
        };

        private static MethodInfo[] SingleMethods()
        {
            return new[] {
                typeof(TestSuiteContext.TestContextInitTermTemporalFixed)
                    .GetMethod(nameof(TestSuiteContext.TestContextInitTermTemporalFixed.WithEndDBHistorical)),
                typeof(TestSuiteMultithread)
                    .GetMethod(nameof(TestSuiteMultithread.TestMultithreadStmtDatabaseJoin)),
                typeof(TestSuiteMultithreadWConfig)
                    .GetMethod(nameof(TestSuiteMultithreadWConfig.TestMultithreadContextDBAccess))
            };
        }

        private static IEnumerable<Type> AllTypes()
        {
            return typeof(TestEPLDatabaseRequiresAttributeCoverage).Assembly.GetTypes();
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

        // The type's own attribute or a base class's. A containing class does not count.
        private static bool IsCovered(Type type) => type.IsDefined(typeof(RequiresDatabaseAttribute), true);

        private static bool HasTests(Type type)
        {
            return type.GetMethods().Any(
                method => method.GetCustomAttributes(true).Any(a => a is ISimpleTestBuilder || a is ITestBuilder));
        }

        private static IEnumerable<Type> NestedTypes(Type type)
        {
            return type
                .GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
                .SelectMany(nested => new[] { nested }.Concat(NestedTypes(nested)));
        }

        [Test]
        public void ListedSuitesAndMethodsRequireDatabase()
        {
            var missingTypes = SuiteClasses
                .Where(type => !type.IsDefined(typeof(RequiresDatabaseAttribute), false))
                .Select(NameOf);
            var missingMethods = SingleMethods()
                .Where(method => !method.IsDefined(typeof(RequiresDatabaseAttribute), false))
                .Select(NameOf);

            Assert.That(missingTypes.Concat(missingMethods).ToList(), Is.Empty);
        }

        [Test]
        public void NestedFixturesRequireDatabaseThemselves()
        {
            var nested = AllTypes()
                .Where(type => SuiteClasses.Contains(type) || IsCovered(type))
                .SelectMany(NestedTypes)
                .Where(HasTests)
                .Distinct()
                .ToList();

            Assert.That(NestedFixtures.Except(nested).Select(NameOf).ToList(), Is.Empty);
            Assert.That(nested.Where(type => !IsCovered(type)).Select(NameOf).ToList(), Is.Empty);
        }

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
        public void NothingElseCarriesTheAttribute()
        {
            var carriers = AllTypes()
                .Where(type => type.IsDefined(typeof(RequiresDatabaseAttribute), false))
                .Select(NameOf)
                .Concat(
                    AllMethods()
                        .Where(method => method.IsDefined(typeof(RequiresDatabaseAttribute), false))
                        .Select(NameOf))
                .ToList();

            var expected = SuiteClasses
                .Concat(NestedFixtures)
                .Select(NameOf)
                .Concat(SingleMethods().Select(NameOf))
                .ToList();

            Assert.That(carriers, Is.EquivalentTo(expected));
        }
    }
} // end of namespace
