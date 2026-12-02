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
using com.espertech.esper.common.@internal.compile.compiler;
using com.espertech.esper.common.@internal.compile.stage3;
using com.espertech.esper.common.@internal.epl.expression.core;
using com.espertech.esper.compat.collections;
using com.espertech.esper.compat.function;

namespace com.espertech.esper.common.@internal.epl.classprovided.compiletime
{
    public class ClassProvidedPrecompileUtil
    {
        public static ClassProvidedPrecompileResult CompileClassProvided(
            IList<string> classTexts,
            Consumer<CompiledAssembly> compileResultConsumer,
            StatementCompileTimeServices compileTimeServices,
            ClassProvidedPrecompileResult optionalPrior)
        {
            if (classTexts == null || classTexts.IsEmpty()) {
                return ClassProvidedPrecompileResult.EMPTY;
            }

            classTexts = classTexts.Where(_ => !string.IsNullOrWhiteSpace(_)).ToList();
            if (classTexts.IsEmpty()) {
                return ClassProvidedPrecompileResult.EMPTY;
            }

            if (!compileTimeServices.Configuration.Compiler.ByteCode.IsAllowInlinedClass) {
                throw new ExprValidationException("Inlined-class compilation has been disabled by configuration");
            }

            var optionalPriorClasses = (optionalPrior?.Classes ?? EmptyList<Type>.Instance);
            var existingTypes = new Dictionary<String, Type>();
            existingTypes.PutAll(optionalPriorClasses.Select(_ => new KeyValuePair<string, Type>(_.FullName, _)));
            //var existingTypesSet = new HashSet<string>(existingTypes.Select(_ => _.FullName));

            // In .NET our classes must be part of an assembly.  This is different from Java, where each class 
            // can be compiled into its own .class file.  Technically, we can create netmodules, but even then
            // its a container for classes.

            var allTypes = compileTimeServices.CompilerAbstraction.NewArtifactCollection();

            var ctx = new CompilerAbstractionCompilationContext(
                compileTimeServices.Services, compileResultConsumer, EmptyList<EPCompiled>.Instance);
            var result = compileTimeServices.CompilerAbstraction.CompileSources(
                classTexts, ctx, allTypes);

            var compiledAssembly = result.CompiledAssembly;
            foreach (var exportedTypeName in compiledAssembly.TypeNames) {
                if (existingTypes.ContainsKey(exportedTypeName)) {
                    throw new ExprValidationException("Duplicate class by name '" + exportedTypeName + "'");
                }
            }

            // the compiler reflects over the classes (single-row functions, aggregation forges, types used in
            // expressions), so they are loaded here: into the compile's own load context, which is disposed when the
            // compile returns.  A deployment loads its own copy into its deployment's context.

            var assembly = compileTimeServices.Services.LoadContext.Load(compiledAssembly);
            foreach (var exportedType in assembly.ExportedTypes) {
                existingTypes.Add(exportedType.FullName!, exportedType);
            }

            return new ClassProvidedPrecompileResult(compiledAssembly, existingTypes.Values.ToList());
        }
    }
} // end of namespace