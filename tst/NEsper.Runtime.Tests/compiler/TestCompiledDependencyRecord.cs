using System;
using System.Collections.Generic;
using System.Linq;

using com.espertech.esper.common.client.configuration;
using com.espertech.esper.runtime.compiler.support;

using NUnit.Framework;

using static com.espertech.esper.runtime.compiler.support.SupportCompileCache;

namespace com.espertech.esper.runtime.compiler
{
    /// <summary>
    /// What the manifest of a compiled module says it was compiled against.
    /// </summary>
    [TestFixture]
    public class TestCompiledDependencyRecord : AbstractRuntimeTest
    {
        private static SupportLibrary Build(
            string name,
            string source,
            params SupportLibrary[] references)
        {
            var library = SupportLibrary.Emit(name, source, "1.0.0.0", references);
            library.LoadInDefaultContext();
            return library;
        }

        private static Type TypeOf(
            SupportLibrary library,
            string typeName)
        {
            return library.LoadInDefaultContext().GetType(library.Name + "." + typeName, true);
        }

        private static void AssertListed(
            List<dynamic> dependencies,
            SupportLibrary library)
        {
            var entries = dependencies.Where(_ => (string) _.Name == library.Name).ToList();
            Assert.That(entries, Has.Count.EqualTo(1), $"the record does not name {library.Name} exactly once");
            var entry = entries[0];
            Assert.That(Convert.ToString((object) entry.Version), Is.EqualTo("1.0.0.0"));
            Assert.That(Convert.ToString((object) entry.ContentIdentity), Is.Not.Null.And.Not.Empty);
        }

        [Test]
        public void RecordNamesEveryApplicationAssemblyTheModuleUses()
        {
            var eventName = SupportLibrary.NewName("Events");
            var events = Build(eventName, SupportDependencyLibraries.Event(eventName));
            var functionName = SupportLibrary.NewName("Functions");
            var functions = Build(functionName, SupportDependencyLibraries.Functions(functionName));

            var configuration = new Configuration(Container);
            configuration.Common.AddEventType("Ev", TypeOf(events, "Ev"));
            configuration.Compiler.AddPlugInSingleRowFunction("twice", functionName + ".Fn", "Twice");
            configuration.Compiler.AddPlugInAggregationFunctionForge("total", functionName + ".TotalForge");

            var compiled = SaveAndRead(
                Compile("@name('s0') select total(twice(Val)) as c from Ev;\n", configuration));
            var dependencies = AssemblyDependencies(compiled);

            AssertListed(dependencies, events);
            AssertListed(dependencies, functions);
            var names = dependencies.Select(_ => (string) _.Name).ToList();
            foreach (var own in new[] { "NEsper.Common", "NEsper.Compat", "NEsper.Compiler" }) {
                var entry = dependencies.Single(_ => (string) _.Name == own);
                Assert.That(Convert.ToString((object) entry.Version), Is.Not.Null.And.Not.Empty);
                Assert.That(Convert.ToString((object) entry.ContentIdentity), Is.Not.Null.And.Not.Empty);
            }

            Assert.That(names.Intersect(AssemblyNames(compiled)), Is.Empty, "the module's own assemblies are listed");
        }

        [Test]
        public void RecordIncludesConstantBaseTypeInterfaceAndImportAssemblies()
        {
            var constantName = SupportLibrary.NewName("Constants");
            var constants = Build(constantName, SupportDependencyLibraries.Constant(constantName, 10));
            var baseName = SupportLibrary.NewName("Bases");
            var bases = Build(
                baseName,
                $"namespace {baseName} {{ public class EvBase {{ public int Val {{ get; set; }} }} }}");
            var interfaceName = SupportLibrary.NewName("Interfaces");
            var interfaces = Build(
                interfaceName,
                $"namespace {interfaceName} {{ public interface IMarked {{ }} }}");
            var derivedName = SupportLibrary.NewName("Derived");
            var derived = Build(
                derivedName,
                $"namespace {derivedName} {{ public class Ev : {baseName}.EvBase, {interfaceName}.IMarked {{ }} }}",
                bases,
                interfaces);
            var importName = SupportLibrary.NewName("Imports");
            var imports = Build(
                importName,
                $"namespace {importName} {{ public static class Imported {{ " +
                "public static int Square(int value) { return value * value; } } }");

            var configuration = new Configuration(Container);
            configuration.Common.AddEventType("Ev", TypeOf(derived, "Ev"));

            var compiled = SaveAndRead(
                Compile(
                    $"@name('s0') select {importName}.Imported.Square(Val) + {constantName}.Limits.Max as c from Ev;\n",
                    configuration));
            var dependencies = AssemblyDependencies(compiled);

            AssertListed(dependencies, constants);
            AssertListed(dependencies, derived);
            AssertListed(dependencies, bases);
            AssertListed(dependencies, interfaces);
            AssertListed(dependencies, imports);
        }

        [Test]
        public void RecordNamesPathModules()
        {
            var parent = Compile(
                "module recordParent;\n" +
                "@public @buseventtype create schema ParentEvent(Val int);\n" +
                "@public create window ParentWindow#keepall as ParentEvent;\n",
                new Configuration(Container));

            var child = SaveAndRead(
                Compile("@name('s0') select Val as c from ParentWindow;\n", new Configuration(Container), parent));

            var pathModules = new List<dynamic>();
            foreach (var module in Dependencies(child).PathModules) {
                pathModules.Add(module);
            }

            Assert.That(pathModules, Has.Count.EqualTo(1));
            Assert.That((string) pathModules[0].ModuleName, Is.EqualTo("recordParent"));
            Assert.That(Convert.ToString((object) pathModules[0].Identity), Is.Not.Null.And.Not.Empty);
            var names = new List<string>();
            foreach (var name in pathModules[0].AssemblyNames) {
                names.Add((string) name);
            }

            Assert.That(names, Is.SubsetOf(AssemblyNames(parent)).And.Not.Empty);
            Assert.That(
                AssemblyDependencies(child).Select(_ => (string) _.Name).Intersect(AssemblyNames(parent)),
                Is.Empty,
                "a path module's generated assemblies are listed as application assemblies");
        }
    }
}
