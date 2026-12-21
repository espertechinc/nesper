using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Reflection;

using NUnit.Framework;
using NUnit.Framework.Legacy;

namespace com.espertech.esper.common.@internal.db.drivers
{
    [TestFixture]
    public class TestConnectionPool
    {
        private class FakeDbConnection : DbConnection
        {
            private ConnectionState _state = ConnectionState.Closed;

            public int CommandCount;
            public bool Disposed;

            public void SetState(ConnectionState state)
            {
                _state = state;
            }

            public override string ConnectionString { get; set; } = "";
            public override string Database => "fake";
            public override string DataSource => "fake";
            public override string ServerVersion => "1";
            public override ConnectionState State => _state;

            public override void ChangeDatabase(string databaseName)
            {
            }

            public override void Close()
            {
                _state = ConnectionState.Closed;
            }

            public override void Open()
            {
                _state = ConnectionState.Open;
            }

            protected override DbCommand CreateDbCommand()
            {
                CommandCount++;
                throw new NotSupportedException();
            }

            protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
            {
                throw new NotSupportedException();
            }

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing);
            }
        }

        private List<FakeDbConnection> _created;
        private ConnectionPool _pool;

        [SetUp]
        public void SetUp()
        {
            _created = new List<FakeDbConnection>();
            _pool = new ConnectionPool(
                "fake",
                cs => {
                    var c = new FakeDbConnection();
                    c.Open();
                    _created.Add(c);
                    return c;
                });
        }

        [TearDown]
        public void TearDown()
        {
            _pool.Dispose();
        }

        [Test]
        public void TestAcquireReturnsPooledConnection()
        {
            var connection = _pool.Acquire();
            var pooled = connection as ConnectionPool.PooledConnection;
            ClassicAssert.IsNotNull(pooled);
            ClassicAssert.AreSame(_created[0], pooled.RealConnection);
        }

        [Test]
        public void TestCloseClearsRealConnection()
        {
            var pooled = (ConnectionPool.PooledConnection) _pool.Acquire();
            pooled.Close();
            ClassicAssert.IsNull(pooled.RealConnection);
        }

        [Test]
        public void TestDisposeClearsRealConnection()
        {
            var pooled = (ConnectionPool.PooledConnection) _pool.Acquire();
            pooled.Dispose();
            ClassicAssert.IsNull(pooled.RealConnection);
        }

        [Test]
        public void TestRealConnectionIsPublicReadOnly()
        {
            var property = typeof(ConnectionPool.PooledConnection).GetProperty(
                "RealConnection",
                BindingFlags.Public | BindingFlags.Instance);
            ClassicAssert.IsNotNull(property);
            ClassicAssert.IsNotNull(property.GetGetMethod());
            ClassicAssert.IsNull(property.GetSetMethod());
            ClassicAssert.IsTrue(typeof(ConnectionPool.PooledConnection).IsNestedPublic);
        }

        [Test]
        public void TestNoValidationOnAcquire()
        {
            var first = (ConnectionPool.PooledConnection) _pool.Acquire();
            var real = first.RealConnection;
            first.Close();

            var second = (ConnectionPool.PooledConnection) _pool.Acquire();
            ClassicAssert.AreSame(real, second.RealConnection);
            ClassicAssert.AreEqual(1, _created.Count);
            ClassicAssert.AreEqual(0, _created[0].CommandCount);
        }

        [Test]
        public void TestClosedConnectionDropped()
        {
            var first = (ConnectionPool.PooledConnection) _pool.Acquire();
            var firstReal = (FakeDbConnection) first.RealConnection;
            firstReal.SetState(ConnectionState.Closed);
            first.Close();

            var second = (ConnectionPool.PooledConnection) _pool.Acquire();
            ClassicAssert.AreEqual(2, _created.Count);
            ClassicAssert.IsTrue(firstReal.Disposed);
            ClassicAssert.AreNotSame(firstReal, second.RealConnection);
        }

        [Test]
        public void TestConstructorSignature()
        {
            using var pool = new ConnectionPool("cs", cs => new FakeDbConnection());
            using var sized = new ConnectionPool("cs", cs => new FakeDbConnection(), 3);
            ClassicAssert.IsNotNull(pool.Acquire());
            ClassicAssert.IsNotNull(sized.Acquire());
        }
    }
}
