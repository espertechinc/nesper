///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System.Collections.Generic;

using com.espertech.esper.common.client;
using com.espertech.esper.common.@internal.context.util;
using com.espertech.esper.common.@internal.epl.agg.core;
using com.espertech.esper.common.@internal.epl.expression.core;
using com.espertech.esper.common.@internal.epl.table.strategy;

namespace com.espertech.esper.common.@internal.context.airegistry
{
    /// <summary>
    ///     Table access of a stateless statement in a context.
    ///     <para />
    ///     The statement runs without a lock, so a sender can still be inside it when its partition ends and the
    ///     registry gives up the partition's strategy. And a table read in the stream's filter runs while events are
    ///     matched, which can be before the registry has the strategy. The strategy is therefore taken from the
    ///     partition's own context, which has it from before the stream is live for as long as a sender uses it.
    /// </summary>
    public class AIRegistryTableAccessStateless : ExprTableEvalStrategy
    {
        private readonly ExprTableEvalStrategy _registry;
        private readonly int _tableAccessNumber;

        /// <summary>
        ///     Ctor.
        /// </summary>
        /// <param name="registry">the registry's table access, for a context that has no strategies of its own</param>
        /// <param name="tableAccessNumber">number of the table access in the statement</param>
        public AIRegistryTableAccessStateless(
            ExprTableEvalStrategy registry,
            int tableAccessNumber)
        {
            _registry = registry;
            _tableAccessNumber = tableAccessNumber;
        }

        public object Evaluate(
            EventBean[] eventsPerStream,
            bool isNewData,
            ExprEvaluatorContext exprEvaluatorContext)
        {
            return Strategy(exprEvaluatorContext).Evaluate(eventsPerStream, isNewData, exprEvaluatorContext);
        }

        public ICollection<EventBean> EvaluateGetROCollectionEvents(
            EventBean[] eventsPerStream,
            bool isNewData,
            ExprEvaluatorContext context)
        {
            return Strategy(context).EvaluateGetROCollectionEvents(eventsPerStream, isNewData, context);
        }

        public EventBean EvaluateGetEventBean(
            EventBean[] eventsPerStream,
            bool isNewData,
            ExprEvaluatorContext context)
        {
            return Strategy(context).EvaluateGetEventBean(eventsPerStream, isNewData, context);
        }

        public ICollection<object> EvaluateGetROCollectionScalar(
            EventBean[] eventsPerStream,
            bool isNewData,
            ExprEvaluatorContext context)
        {
            return Strategy(context).EvaluateGetROCollectionScalar(eventsPerStream, isNewData, context);
        }

        public object[] EvaluateTypableSingle(
            EventBean[] eventsPerStream,
            bool isNewData,
            ExprEvaluatorContext context)
        {
            return Strategy(context).EvaluateTypableSingle(eventsPerStream, isNewData, context);
        }

        public AggregationRow GetAggregationRow(
            EventBean[] eventsPerStream,
            bool isNewData,
            ExprEvaluatorContext context)
        {
            return Strategy(context).GetAggregationRow(eventsPerStream, isNewData, context);
        }

        private ExprTableEvalStrategy Strategy(ExprEvaluatorContext context)
        {
            // a filter that reads a table is evaluated with a wrapped context
            if (context is ExprEvaluatorContextWTableAccess wrapper) {
                context = wrapper.WrappedContext;
            }

            var strategies = (context as AgentInstanceContext)?.StatelessTableAccesses;
            return strategies == null ? _registry : strategies[_tableAccessNumber];
        }
    }
} // end of namespace
