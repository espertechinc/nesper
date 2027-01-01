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

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.client.configuration.common;
using com.espertech.esper.common.@internal.compile.stage1.spec;
using com.espertech.esper.common.@internal.epl.script.core;
using com.espertech.esper.common.@internal.settings;
using com.espertech.esper.compat;
using com.espertech.esper.compiler.client;
using com.espertech.esper.runtime.client;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
    /// <summary>
    /// A runtime without a timer that has the map event type <c>Item</c> with the numbers <c>N</c> and <c>M</c>,
    /// and a scripting engine whose every script adds its parameters <c>a</c> and <c>b</c>.
    /// </summary>
    internal sealed class SupportItemRuntime : IDisposable
    {
        private readonly Configuration _configuration;
        private readonly EPRuntime _runtime;

        public SupportItemRuntime(Action<Configuration> configure = null)
        {
            _configuration = new Configuration();
            _configuration.Common.AddEventType(
                "Item",
                new Dictionary<string, object> { { "N", typeof(int) }, { "M", typeof(int) } });
            _configuration.Common.Scripting.AddEngine(typeof(SupportAddingScriptingEngine));
            _configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            configure?.Invoke(_configuration);
            _runtime = EPRuntimeProvider.GetRuntime("item-runtime-" + Guid.NewGuid(), _configuration);
        }

        /// <summary>The number of substitution parameters that the deployment listed for the statement "s".</summary>
        public int ParameterCount { get; private set; }

        /// <summary>The rows output so far by the statement "s".</summary>
        public List<object[]> Rows { get; } = new List<object[]>();

        public EPEventService Events => _runtime.EventService;

        /// <summary>
        /// Compiles and deploys a module. Each listed substitution parameter gets the value that the function gives
        /// for its number, counted from one. The named columns of the statement "s" are recorded.
        /// </summary>
        public void Deploy(
            string module,
            Func<int, object> parameterValue,
            params string[] columns)
        {
            var compiled = EPCompilerProvider.Compiler.Compile(module, new CompilerArguments(_configuration));
            var options = new DeploymentOptions().WithStatementSubstitutionParameter(
                context => {
                    var count = context.SubstitutionParameterTypes?.Length ?? 0;
                    if (context.StatementName == "s") {
                        ParameterCount = count;
                    }

                    for (var i = 1; i <= count; i++) {
                        context.SetObject(i, parameterValue(i));
                    }
                });
            var deployment = _runtime.DeploymentService.Deploy(compiled, options);
            deployment.Statements.Single(_ => _.Name == "s").AddListener(
                new DelegateUpdateListener(
                    (
                        sender,
                        args) => {
                        foreach (var bean in args.NewEvents ?? Array.Empty<EventBean>()) {
                            Rows.Add(columns.Select(column => bean.Get(column)).ToArray());
                        }
                    }));
        }

        /// <summary>Sends <c>Item</c> events, each written (N, M).</summary>
        public void Send(params (int N, int M)[] items)
        {
            foreach (var (n, m) in items) {
                Events.SendEventMap(new Dictionary<string, object> { { "N", n }, { "M", m } }, "Item");
            }
        }

        public void Dispose()
        {
            _runtime.Destroy();
        }
    }

    public class SupportAddingScriptingEngine : ScriptingEngine
    {
        public string Language => "Adding";

        public string LanguagePrefix => "js";

        public void Initialize(
            TypeResolver typeResolver,
            ConfigurationCommonScripting scriptingConfiguration)
        {
        }

        public Func<ScriptArgs, object> Compile(
            ExpressionScriptProvided expressionScript,
            ImportService importService)
        {
            // a null counts as zero, so that a script turns a null into a value
            return args => ((int?) args.GetParameter("a") ?? 0) + ((int?) args.GetParameter("b") ?? 0);
        }

        public void Verify(ExpressionScriptProvided script)
        {
        }
    }
}
