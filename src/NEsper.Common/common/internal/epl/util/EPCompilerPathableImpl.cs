///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;

using com.espertech.esper.common.client;
using com.espertech.esper.common.@internal.collection;
using com.espertech.esper.common.@internal.compile.stage1.spec;
using com.espertech.esper.common.@internal.context.compile;
using com.espertech.esper.common.@internal.context.module;
using com.espertech.esper.common.@internal.epl.classprovided.core;
using com.espertech.esper.common.@internal.epl.namedwindow.path;
using com.espertech.esper.common.@internal.epl.script.core;
using com.espertech.esper.common.@internal.epl.table.compiletime;
using com.espertech.esper.common.@internal.epl.variable.compiletime;
using com.espertech.esper.common.@internal.epl.variable.core;
using com.espertech.esper.common.@internal.@event.eventtyperepo;

namespace com.espertech.esper.common.@internal.epl.util
{
    public class EPCompilerPathableImpl : EPCompilerPathable
    {
        public EPCompilerPathableImpl(string optionalModuleName)
        {
            VariablePathRegistry = new PathRegistry<string, VariableMetaData>(PathRegistryObjectType.VARIABLE);
            EventTypePathRegistry = new PathRegistry<string, EventType>(PathRegistryObjectType.EVENTTYPE);
            ExprDeclaredPathRegistry = new PathRegistry<string, ExpressionDeclItem>(PathRegistryObjectType.EXPRDECL);
            NamedWindowPathRegistry = new PathRegistry<string, NamedWindowMetaData>(PathRegistryObjectType.NAMEDWINDOW);
            TablePathRegistry = new PathRegistry<string, TableMetaData>(PathRegistryObjectType.TABLE);
            ContextPathRegistry = new PathRegistry<string, ContextMetaData>(PathRegistryObjectType.CONTEXT);
            ScriptPathRegistry =
                new PathRegistry<NameAndParamNum, ExpressionScriptProvided>(PathRegistryObjectType.SCRIPT);
            ClassProvidedPathRegistry = new PathRegistry<string, ClassProvided>(PathRegistryObjectType.CLASSPROVIDED);
            EventTypePreconfigured = new EventTypeRepositoryImpl(true);
            VariablePreconfigured = new VariableRepositoryPreconfigured();
            OptionalModuleName = optionalModuleName;
        }

        public EPCompilerPathableImpl(
            PathRegistry<string, VariableMetaData> variablePathRegistry,
            PathRegistry<string, EventType> eventTypePathRegistry,
            PathRegistry<string, ExpressionDeclItem> exprDeclaredPathRegistry,
            PathRegistry<string, NamedWindowMetaData> namedWindowPathRegistry,
            PathRegistry<string, TableMetaData> tablePathRegistry,
            PathRegistry<string, ContextMetaData> contextPathRegistry,
            PathRegistry<NameAndParamNum, ExpressionScriptProvided> scriptPathRegistry,
            PathRegistry<string, ClassProvided> classProvidedPathRegistry,
            EventTypeRepositoryImpl eventTypePreconfigured,
            VariableRepositoryPreconfigured variablePreconfigured,
            IReadOnlyList<CompiledAssembly> compiledAssemblies,
            IReadOnlyList<ModuleLoadContext> loadContexts,
            IReadOnlyDictionary<string, IReadOnlyList<CompiledAssembly>> deploymentAssemblies = null)
        {
            CompiledAssemblies = compiledAssemblies ?? Array.Empty<CompiledAssembly>();
            DeploymentAssemblies = deploymentAssemblies ??
                                   new Dictionary<string, IReadOnlyList<CompiledAssembly>>();
            LoadContexts = loadContexts ?? Array.Empty<ModuleLoadContext>();
            VariablePathRegistry = variablePathRegistry;
            EventTypePathRegistry = eventTypePathRegistry;
            ExprDeclaredPathRegistry = exprDeclaredPathRegistry;
            NamedWindowPathRegistry = namedWindowPathRegistry;
            TablePathRegistry = tablePathRegistry;
            ContextPathRegistry = contextPathRegistry;
            ScriptPathRegistry = scriptPathRegistry;
            ClassProvidedPathRegistry = classProvidedPathRegistry;
            EventTypePreconfigured = eventTypePreconfigured;
            VariablePreconfigured = variablePreconfigured;
            OptionalModuleName = null;
        }

        public PathRegistry<string, VariableMetaData> VariablePathRegistry { get; }

        public PathRegistry<string, EventType> EventTypePathRegistry { get; }

        public PathRegistry<string, ExpressionDeclItem> ExprDeclaredPathRegistry { get; }

        public PathRegistry<string, NamedWindowMetaData> NamedWindowPathRegistry { get; }

        public PathRegistry<string, TableMetaData> TablePathRegistry { get; }

        public PathRegistry<string, ContextMetaData> ContextPathRegistry { get; }

        public PathRegistry<NameAndParamNum, ExpressionScriptProvided> ScriptPathRegistry { get; }

        public PathRegistry<string, ClassProvided> ClassProvidedPathRegistry { get; }

        public EventTypeRepositoryImpl EventTypePreconfigured { get; }

        public VariableRepositoryPreconfigured VariablePreconfigured { get; }

        public string OptionalModuleName { get; }

        /// <summary>
        /// The compiled assemblies behind the path: for a runtime path, those of its deployments.  Compiles against
        /// the path reference these.  Empty for a path-cache entry, whose compiled module is itself on the path.
        /// </summary>
        public IReadOnlyList<CompiledAssembly> CompiledAssemblies { get; } = Array.Empty<CompiledAssembly>();

        /// <summary>
        /// The compiled assemblies behind the path, by the deployment id that the path registries tag each object
        /// with: for a runtime path, each deployment's.  A compile against the path records the deployments it uses
        /// in its dependency record.  Empty for a path-cache entry.
        /// </summary>
        public IReadOnlyDictionary<string, IReadOnlyList<CompiledAssembly>> DeploymentAssemblies { get; } =
            new Dictionary<string, IReadOnlyList<CompiledAssembly>>();

        /// <summary>
        /// The load contexts that the path's types and classes were loaded from: for a runtime path, its deployments'
        /// contexts (owned by the runtime); for a path-cache entry, the entry's own context.  A compile against the
        /// path binds references to the path's assemblies through these, so it never loads a second copy.
        /// </summary>
        public IReadOnlyList<ModuleLoadContext> LoadContexts { get; private set; } = Array.Empty<ModuleLoadContext>();

        /// <summary>
        /// Makes this path-cache entry the owner of the load context its types and classes were loaded from.  The
        /// context lives as long as the entry.
        /// </summary>
        /// <param name="loadContext">the context</param>
        public void OwnLoadContext(ModuleLoadContext loadContext)
        {
            LoadContexts = new[] { loadContext };
        }
    }
} // end of namespace