///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

using com.espertech.esper.common.client;
using com.espertech.esper.compat.collections;
using com.espertech.esper.compat.concurrency;
using com.espertech.esper.compat.logging;
using com.espertech.esper.regressionlib.framework;
using com.espertech.esper.regressionlib.support.multithread;
using com.espertech.esper.regressionlib.support.util;

using NUnit.Framework;
using NUnit.Framework.Legacy;

namespace com.espertech.esper.regressionlib.suite.multithread
{
    /// <summary>
    ///     Test for multithread-safety of a time window -based statement.
    /// </summary>
    public class MultithreadViewTimeWindow : RegressionExecution
    {
        private static readonly ILog Log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        public ISet<RegressionFlag> Flags()
        {
            return Collections.Set(RegressionFlag.EXCLUDEWHENINSTRUMENTED, RegressionFlag.MULTITHREADED);
        }

        public void Run(RegressionEnvironment env)
        {
            var numThreads = 2;
            var numEvents = 10000;
            var numStmt = 25;

            Log.Info($"Processing {numEvents} events for {numThreads} threads and {numStmt} statements");
            var listeners = new SupportCountListener[numStmt];
            for (var i = 0; i < numStmt; i++) {
                listeners[i] = new SupportCountListener();
                var stmtName = "stmt" + i;
                var nameAnnotation = "@name('" + stmtName + "')";
                var epl =
                    $"{nameAnnotation}select irstream IntPrimitive, TheString as key from SupportBean#time(1 sec)";
                env.CompileDeploy(epl).Statement(stmtName).AddListener(listeners[i]);
            }

            try {
                TrySend(env, numThreads, numEvents, numStmt, listeners);
            }
            catch (Exception t) {
                throw new EPException(t.Message, t);
            }

            env.UndeployAll();
        }

        private void TrySend(
            RegressionEnvironment env,
            int numThreads,
            int numRepeats,
            int numStmts,
            SupportCountListener[] listeners)
        {
            var executor = Executors.NewFixedThreadPool(
                numThreads,
                new SupportThreadFactory(typeof(MultithreadViewTimeWindow)).ThreadFactory);
            var future = new IFuture<object>[numThreads];
            for (var i = 0; i < numThreads; i++) {
                var callable = new SendEventCallable(i, env.Runtime, new GeneratorEnumerator(numRepeats));
                future[i] = executor.Submit(callable);
            }

            Log.Info("Waiting for threadpool shutdown");
            executor.Shutdown();
            executor.AwaitTermination(TimeSpan.FromSeconds(30));

            for (var i = 0; i < numThreads; i++) {
                Assert.That(future[i].GetValue(TimeSpan.FromSeconds(5)), Is.True);
            }

            // set time to a large value
            Log.Info("Waiting for calm down");
            Thread.Sleep(5000);

            // Assert results
            var totalExpected = numThreads * numRepeats;

            // assert new data
            for (var i = 0; i < numStmts; i++) {
                var count = listeners[i].CountNew;
                ClassicAssert.AreEqual(count, totalExpected);
                var countOld = listeners[i].CountNew;
                ClassicAssert.AreEqual(countOld, totalExpected);
            }
        }
    }
} // end of namespace