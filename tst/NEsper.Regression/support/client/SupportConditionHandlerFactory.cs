///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;

using com.espertech.esper.common.client.hook.condition;
using com.espertech.esper.runtime.client;
using com.espertech.esper.runtime.@internal.kernel.service;

namespace com.espertech.esper.regressionlib.support.client
{
    /// <summary>
    /// Condition handler factory for regression tests. It keeps no static state: each handler
    /// keeps the factory context it was created with, and the runtime holds the handler, so a
    /// test finds its own runtime's handler through <see cref="GetSupportHandler"/>.
    /// </summary>
    public class SupportConditionHandlerFactory : ConditionHandlerFactory
    {
        public ConditionHandler GetHandler(ConditionHandlerFactoryContext context)
        {
            return new SupportConditionHandler(context).Handle;
        }

        /// <summary>
        /// Returns the handler this factory created for the given runtime, read from the
        /// runtime's current services.
        /// </summary>
        public static SupportConditionHandler GetSupportHandler(EPRuntime runtime)
        {
            var handlers = ((EPRuntimeSPI) runtime).ServicesContext.ExceptionHandlingService.ConditionHandlers;
            for (var i = handlers.Count - 1; i >= 0; i--) {
                if (handlers[i]?.Target is SupportConditionHandler supportHandler) {
                    return supportHandler;
                }
            }

            throw new InvalidOperationException(
                "No support condition handler is registered for runtime '" + runtime.URI + "'");
        }

        public class SupportConditionHandler
        {
            public SupportConditionHandler(ConditionHandlerFactoryContext factoryContext)
            {
                FactoryContext = factoryContext;
            }

            public ConditionHandlerFactoryContext FactoryContext { get; }

            public IList<ConditionHandlerContext> Contexts { get; } = new List<ConditionHandlerContext>();

            public void Handle(ConditionHandlerContext context)
            {
                Contexts.Add(context);
            }

            public IList<ConditionHandlerContext> GetAndResetContexts()
            {
                IList<ConditionHandlerContext> result = new List<ConditionHandlerContext>(Contexts);
                Contexts.Clear();
                return result;
            }
        }
    }
} // end of namespace
