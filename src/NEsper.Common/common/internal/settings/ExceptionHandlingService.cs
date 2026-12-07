///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.hook.condition;
using com.espertech.esper.common.client.hook.exception;
using com.espertech.esper.common.client.util;
using com.espertech.esper.common.@internal.context.util;
using com.espertech.esper.common.@internal.epl.expression.core;
using com.espertech.esper.compat.collections;
using com.espertech.esper.compat.logging;

namespace com.espertech.esper.common.@internal.settings
{
    public class ExceptionHandlingService
    {
        private static readonly ILog Log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        public ExceptionHandlingService(
            string runtimeUri,
            IEnumerable<ExceptionHandler> exceptionHandlers,
            IEnumerable<ConditionHandler> conditionHandlers)
        {
            RuntimeURI = runtimeUri;

            foreach (var handler in exceptionHandlers) {
                UnhandledException += handler;
            }

            foreach (var handler in conditionHandlers) {
                UnhandledCondition += handler;
            }
        }

        public string RuntimeURI { get; }


        public event ExceptionHandler UnhandledException;

        public event ConditionHandler UnhandledCondition;

        /// <summary>
        /// Returns a snapshot of the condition handlers registered with this service, in the order
        /// they were added. Never null; changing the returned list does not change the service.
        /// </summary>
        public IList<ConditionHandler> ConditionHandlers {
            get {
                var result = new List<ConditionHandler>();
                var invocationList = UnhandledCondition?.GetInvocationList();
                if (invocationList != null) {
                    foreach (var handler in invocationList) {
                        result.Add((ConditionHandler) handler);
                    }
                }

                return result;
            }
        }
        //public event ExceptionHandlerInboundPool InboundPoolHandler;

        public void HandleCondition(
            BaseCondition condition,
            StatementContext statement)
        {
            var optionalEPL = (string)statement.StatementInformationals.Properties.Get(StatementProperty.EPL);
            HandleCondition(condition, statement.DeploymentId, statement.StatementName, optionalEPL);
        }

        public void HandleCondition(
            BaseCondition condition,
            ExprEvaluatorContext exprEvaluatorContext)
        {
            HandleCondition(
                condition,
                exprEvaluatorContext.DeploymentId,
                exprEvaluatorContext.StatementName,
                exprEvaluatorContext.EPLWhenAvailable);
        }

        public void HandleCondition(
            BaseCondition condition,
            string deploymentId,
            string statementName,
            string optionalEPL)
        {
            if (UnhandledCondition == null) {
                var message = "Condition encountered processing deployment id '" +
                              deploymentId +
                              "' statement '" +
                              statementName +
                              "'";

                if (optionalEPL != null) {
                    message += " statement text '" + optionalEPL + "'";
                }

                message += " :" + condition.ToString();
                Log.Info(message);
                return;
            }


            UnhandledCondition(
                new ConditionHandlerContext(
                    RuntimeURI,
                    statementName,
                    deploymentId,
                    condition));
        }

        public void HandleException(
            Exception ex,
            EPStatementAgentInstanceHandle handle,
            ExceptionHandlerExceptionType type,
            EventBean optionalCurrentEvent)
        {
            HandleException(
                ex,
                handle.StatementHandle.DeploymentId,
                handle.StatementHandle.StatementName,
                handle.StatementHandle.OptionalStatementEPL,
                type,
                optionalCurrentEvent);
        }

        public void HandleException(
            Exception ex,
            string deploymentId,
            string statementName,
            string optionalEPL,
            ExceptionHandlerExceptionType type,
            EventBean optionalCurrentEvent)
        {
            if (UnhandledException == null) {
                var writer = new StringWriter();
                if (type == ExceptionHandlerExceptionType.PROCESS) {
                    writer.Write("Exception encountered processing ");
                }
                else {
                    writer.Write("Exception encountered performing instance stop for ");
                }

                writer.Write("deployment-id '");
                writer.Write(deploymentId);
                writer.Write("' ");
                writer.Write("statement '");
                writer.Write(statementName);
                writer.Write("'");
                if (optionalEPL != null) {
                    writer.Write(" expression '");
                    writer.Write(optionalEPL);
                    writer.Write("'");
                }

                writer.Write(" : ");
                writer.Write(ex.Message);

                var message = writer.ToString();

                if (type == ExceptionHandlerExceptionType.PROCESS) {
                    Log.Error(message, ex);
                }
                else {
                    Log.Warn(message, ex);
                }

                return;
            }

            UnhandledException?.Invoke(
                this,
                new ExceptionHandlerEventArgs {
                    Context = new ExceptionHandlerContext(
                        RuntimeURI,
                        ex,
                        deploymentId,
                        statementName,
                        optionalEPL,
                        type,
                        optionalCurrentEvent)
                });
        }

        public void HandleInboundPoolException(
            string engineURI,
            Exception exception,
            object @event)
        {
            UnhandledException?.Invoke(
                this,
                new ExceptionHandlerEventArgs {
                    InboundPoolContext = new ExceptionHandlerContextUnassociated(engineURI, exception, @event)
                });
        }
    }
}