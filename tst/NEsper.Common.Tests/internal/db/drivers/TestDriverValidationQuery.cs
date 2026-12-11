using System;
using System.Data.Common;
using System.Reflection;

using com.espertech.esper.common.@internal.db;
using com.espertech.esper.common.@internal.db.drivers;
using com.espertech.esper.epl.db.drivers;

using Npgsql;

using NUnit.Framework;
using NUnit.Framework.Legacy;

namespace com.espertech.esper.common.@internal.db.drivers
{
    [TestFixture]
    public class TestDriverValidationQuery
    {
        private class FakeDbDriver : BaseDbDriver
        {
            protected override DbConnectionStringBuilder CreateConnectionStringBuilder()
            {
                return new DbConnectionStringBuilder();
            }

            protected override string ParamPrefix => "@";

            public override DbConnection CreateConnection()
            {
                throw new NotSupportedException();
            }
        }

        private class OracleLikeDriver : FakeDbDriver
        {
            public override string ValidationQuery => "select 1 from dual";
        }

        [Test]
        public void TestBaseDefault()
        {
            ClassicAssert.AreEqual("select 1", new FakeDbDriver().ValidationQuery);
        }

        [Test]
        public void TestReachableThroughInterface()
        {
            DbDriver driver = new FakeDbDriver();
            ClassicAssert.AreEqual("select 1", driver.ValidationQuery);
        }

        [Test]
        public void TestOverrideOnly()
        {
            DbDriver driver = new OracleLikeDriver();
            ClassicAssert.AreEqual("select 1 from dual", driver.ValidationQuery);
        }

        [Test]
        public void TestPgSql()
        {
            ClassicAssert.AreEqual("select 1", new DbDriverPgSQL(false).ValidationQuery);
            ClassicAssert.AreEqual("select 1", new DbDriverPgSQL(true).ValidationQuery);
        }

        [Test]
        public void TestGenericInheritsDefault()
        {
            var driver = new DbDriverGeneric(NpgsqlFactory.Instance, false, ":");
            ClassicAssert.AreEqual("select 1", driver.ValidationQuery);
        }

        [Test]
        public void TestBaseMemberIsPublicVirtual()
        {
            var property = typeof(BaseDbDriver).GetProperty("ValidationQuery", BindingFlags.Public | BindingFlags.Instance);
            ClassicAssert.IsNotNull(property);
            var getter = property.GetGetMethod();
            ClassicAssert.IsNotNull(getter);
            ClassicAssert.IsTrue(getter.IsVirtual);
            ClassicAssert.IsFalse(getter.IsAbstract);
        }

        [Test]
        public void TestPgSqlDeclaresOwnOverride()
        {
            var property = typeof(DbDriverPgSQL).GetProperty(
                "ValidationQuery",
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            ClassicAssert.IsNotNull(property);
            ClassicAssert.AreEqual(typeof(DbDriverPgSQL), property.DeclaringType);
        }
    }
}
