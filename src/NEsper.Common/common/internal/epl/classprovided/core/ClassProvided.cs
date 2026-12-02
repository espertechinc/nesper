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
using com.espertech.esper.common.client.util;
using com.espertech.esper.common.@internal.bytecodemodel.@base;
using com.espertech.esper.common.@internal.bytecodemodel.model.expression;
using com.espertech.esper.common.@internal.context.aifactory.core;
using com.espertech.esper.common.@internal.context.module;
using com.espertech.esper.compat;

using static com.espertech.esper.common.@internal.bytecodemodel.model.expression.CodegenExpressionBuilder;

namespace com.espertech.esper.common.@internal.epl.classprovided.core
{
    public class ClassProvided
    {
        public ClassProvided()
        {
        }

        /// <summary>
        /// Ctor.
        /// </summary>
        /// <param name="compiledAssembly">the assembly that holds the classes</param>
        /// <param name="loadContext">the load context the classes are loaded from</param>
        /// <param name="className">the class name</param>
        public ClassProvided(
            CompiledAssembly compiledAssembly,
            ModuleLoadContext loadContext,
            string className)
        {
            CompiledAssembly = compiledAssembly;
            LoadContext = loadContext;
            ClassName = className;
        }

        /// <summary>
        /// The assembly that holds the classes.
        /// </summary>
        public CompiledAssembly CompiledAssembly { get; set; }

        /// <summary>
        /// The load context the classes are loaded from: the owner's (a compile, a path-cache entry or a deployment).
        /// The assembly is not kept here, so a compile-time instance does not keep the compile's context alive.
        /// </summary>
        public ModuleLoadContext LoadContext { get; set; }

        public string ModuleName { get; set; }

        public NameAccessModifier Visibility { get; set; } = NameAccessModifier.TRANSIENT;

        public IList<Type> ClassesMayNull { get; private set; }

        public string ClassName { get; set; }

        public void LoadClasses(TypeResolver parentTypeResolver)
        {
            ClassesMayNull = new List<Type>();
            foreach (var clazz in LoadContext.Load(CompiledAssembly).ExportedTypes) {
                ClassesMayNull.Add(clazz);
            }
        }

        public CodegenExpression Make(
            CodegenMethodScope parent,
            CodegenClassScope classScope,
            ModuleClassProvidedInitializeSymbol symbols)
        {
            var method = parent
                .MakeChild(typeof(ClassProvided), GetType(), classScope);
            method.Block.DeclareVar<ClassProvided>("cp", NewInstance(typeof(ClassProvided)));
            if (CompiledAssembly != null) {
                var initSvc = symbols.GetAddInitSvc(method);
                method.Block
                    .SetProperty(
                        Ref("cp"),
                        "CompiledAssembly",
                        ExprDotMethod(initSvc, "ResolveCompiledAssembly", Constant(CompiledAssembly.Name)))
                    .SetProperty(Ref("cp"), "LoadContext", ExprDotName(initSvc, "LoadContext"));
            }

            method.Block
                .SetProperty(Ref("cp"), "ClassName", Constant(ClassName))
                .SetProperty(Ref("cp"), "ModuleName", Constant(ModuleName))
                .SetProperty(Ref("cp"), "Visibility", Constant(Visibility))
                .MethodReturn(Ref("cp"));
            return LocalMethod(method);
        }
    }
} // end of namespace
