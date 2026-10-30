///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.context;
using com.espertech.esper.common.client.fireandforget;
using com.espertech.esper.common.@internal.epl.fafquery.querymethod;
using com.espertech.esper.compat;
using com.espertech.esper.runtime.@internal.kernel.service;

namespace com.espertech.esper.runtime.@internal.kernel.faf
{
    /// <summary>
    ///     Provides prepared query functionality.
    /// </summary>
    public class EPPreparedQueryImpl : EPFireAndForgetPreparedQuery
    {
        private readonly EPServicesContext epServicesContext;
        private readonly FAFQueryMethodProvider queryMethodProvider;
        private readonly FAFQueryMethodSessionPrepared prepared;
        private readonly AtomicBoolean serviceStatusProvider;
        private readonly FAFQueryArtifactScope artifactScope;

        public EPPreparedQueryImpl(
            AtomicBoolean serviceStatusProvider,
            FAFQueryMethodProvider queryMethodProvider,
            FAFQueryMethodSessionPrepared prepared,
            EPServicesContext epServicesContext,
            FAFQueryArtifactScope artifactScope = null)
        {
            this.serviceStatusProvider = serviceStatusProvider;
            this.queryMethodProvider = queryMethodProvider;
            this.prepared = prepared;
            this.epServicesContext = epServicesContext;
            this.artifactScope = artifactScope;
            artifactScope?.MaterializeAll();
        }

        public void Close()
        {
            prepared.Close();
            artifactScope?.Dispose();
        }

        public EPFireAndForgetQueryResult Execute()
        {
            return ExecuteInternal(null);
        }

        public EPFireAndForgetQueryResult Execute(ContextPartitionSelector[] contextPartitionSelectors)
        {
            if (contextPartitionSelectors == null) {
                throw new ArgumentException("No context partition selectors provided");
            }

            return ExecuteInternal(contextPartitionSelectors);
        }

        public EventType EventType => queryMethodProvider.QueryMethod.EventType;

        private EPFireAndForgetQueryResult ExecuteInternal(ContextPartitionSelector[] contextPartitionSelectors)
        {
            try {
                FAFQueryMethodAssignerSetter setter = queryMethodProvider.SubstitutionFieldSetter;
                var result = prepared.Execute(
                    serviceStatusProvider, setter, contextPartitionSelectors, epServicesContext.ContextManagementService);
                return new EPQueryResultImpl(result);
            }
            catch (Exception ex) {
                throw new EPException(ex.Message, ex);
            }
        }
    }
} // end of namespace