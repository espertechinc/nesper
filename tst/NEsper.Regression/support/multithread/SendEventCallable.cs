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

using com.espertech.esper.compat;
using com.espertech.esper.compat.logging;
using com.espertech.esper.runtime.client;

namespace com.espertech.esper.regressionlib.support.multithread
{
    public class SendEventCallable : ICallable<object>
    {
        private static readonly ILog Log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);
        private readonly IEnumerator<object> events;
        private readonly EPRuntime runtime;
        private readonly int threadNum;

        public SendEventCallable(
            int threadNum,
            EPRuntime runtime,
            IEnumerator<object> events)
        {
            this.threadNum = threadNum;
            this.runtime = runtime;
            this.events = events;
        }

        public object Call()
        {
            Log.Info(".call Thread " + Thread.CurrentThread.ManagedThreadId + " starting");
            try {
                while (events.MoveNext()) {
                    var @event = events.Current;
                    runtime.EventService.SendEventBean(@event, @event.GetType().Name);
                }
            }
            catch (Exception ex) {
                Log.Error("Error in thread " + threadNum, ex);
                return ex;
            }

            Log.Info(".call Thread " + Thread.CurrentThread.ManagedThreadId + " done");
            return true;
        }
    }
} // end of namespace