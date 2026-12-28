using System;
using System.Collections.Generic;
using System.Linq;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.client.configuration.common;
using com.espertech.esper.common.@internal.compile.stage1.spec;
using com.espertech.esper.common.@internal.epl.script.core;
using com.espertech.esper.common.@internal.settings;
using com.espertech.esper.common.@internal.support;
using com.espertech.esper.compat;
using com.espertech.esper.compiler.client;
using com.espertech.esper.runtime.client;
using com.espertech.esper.runtime.compiler.support;

using NUnit.Framework;

using static com.espertech.esper.runtime.compiler.support.SupportCompileCache;

namespace com.espertech.esper.runtime.compiler
{
    /// <summary>
    /// Deploying a module whose path dependency is not deployed as compiled is refused: with a precondition
    /// exception when no object of that name is deployed, and with a strict-binding refusal when another compile of
    /// its module is deployed.
    /// </summary>
    [TestFixture]
    public class TestDeployPathPrecondition : AbstractRuntimeTest
    {
        private const string PRECONDITION = "A precondition is not satisfied: Required dependency ";

        private const string SINGLE_ROW_CLASS =
            "@public create inlined_class \"\"\"\n" +
            " namespace %NAMESPACE% {\n" +
            "   [com.espertech.esper.common.client.hook.singlerowfunc.ExtensionSingleRowFunction(Name=\"multiply\", MethodName=\"Multiply\")]\n" +
            "   public class MyClass {\n" +
            "     public static int Multiply(int a, int b) {\n" +
            "        %BEHAVIOR%\n" +
            "      }\n" +
            "    }\n" +
            " }\n" +
            "\"\"\";\n";

        private Configuration NewConfiguration()
        {
            var configuration = new Configuration(Container);
            configuration.Common.AddEventType(typeof(SupportBean));
            configuration.Common.AddEventType(typeof(SupportBean_S0));
            configuration.Common.Scripting.AddEngine(typeof(SupportStubScriptingEngine));
            return configuration;
        }

        private static EPCompiled CompileOnRuntime(
            string epl,
            Configuration configuration,
            EPRuntime runtime,
            params EPCompiled[] path)
        {
            var arguments = new CompilerArguments(configuration);
            arguments.Path.Add(runtime.RuntimePath);
            foreach (var parent in path) {
                arguments.Path.Add(parent);
            }

            return EPCompilerProvider.Compiler.Compile(epl, arguments);
        }

        private static EPDeployPreconditionException AssertPrecondition(
            EPRuntime runtime,
            EPCompiled compiled,
            string text,
            string[] expectedDeployments)
        {
            var exception = Assert.Throws<EPDeployPreconditionException>(
                () => runtime.DeploymentService.Deploy(compiled));
            Assert.That(exception.RolloutItemNumber, Is.EqualTo(-1));
            Assert.That(exception.Message, Is.EqualTo(PRECONDITION + text + " cannot be found"));
            Assert.That(runtime.DeploymentService.Deployments, Is.EquivalentTo(expectedDeployments));
            return exception;
        }

        private static string MessageChain(Exception exception)
        {
            var messages = new List<string>();
            for (var e = exception; e != null; e = e.InnerException) {
                messages.Add(e.Message);
            }

            return string.Join(" | ", messages);
        }

        [Test]
        [TestCase(
            "@public create variable string somevariable = 'a'",
            "select somevariable from SupportBean",
            "variable 'somevariable'")]
        [TestCase(
            "@public create window SimpleWindow#keepall as SupportBean",
            "select * from SimpleWindow",
            "named window 'SimpleWindow'")]
        [TestCase(
            "@public create table SimpleTable(col1 string)",
            "select * from SimpleTable",
            "table 'SimpleTable'")]
        [TestCase(
            "@public create schema MySchema(col1 string)",
            "insert into MySchema select 'a' as col1 from SupportBean",
            "event type 'MySchema'")]
        [TestCase(
            "@public create context MyContext partition by TheString from SupportBean",
            "context MyContext select * from SupportBean",
            "context 'MyContext'")]
        [TestCase(
            "@public create expression someexpression { 0 }",
            "select someexpression() from SupportBean",
            "declared-expression 'someexpression'")]
        [TestCase(
            "@public create expression double myscript(stringvalue) [0]",
            "select myscript('abc') from SupportBean",
            "script 'myscript'")]
        [TestCase(
            "@public create inlined_class \"\"\" public class MyClass { public static string DoIt() { return \"def\"; } }\"\"\";\n",
            "select MyClass.DoIt() from SupportBean",
            "application-inlined class 'MyClass'")]
        public void DeployWithNeverDeployedPathObjectThrowsPrecondition(
            string createEpl,
            string useEpl,
            string text)
        {
            var configuration = NewConfiguration();
            var parent = Compile(createEpl, configuration);
            var compiled = Compile(useEpl, configuration, parent);

            WithRuntime(
                configuration,
                runtime => AssertPrecondition(runtime, compiled, text, new string[0]));
        }

        [Test]
        public void DeployWithPathObjectOfNamedModuleNotDeployedThrowsPrecondition()
        {
            var configuration = NewConfiguration();
            var windowAbc = Compile("module ABC; @public create window MyWindow#keepall as SupportBean", configuration);
            var windowDef = Compile("module DEF; @public create window MyWindow#keepall as SupportBean", configuration);
            var insertDef = Compile("insert into MyWindow select * from SupportBean", configuration, windowDef);

            WithRuntime(
                configuration,
                runtime => {
                    var deployedAbc = runtime.DeploymentService.Deploy(windowAbc);
                    AssertPrecondition(
                        runtime,
                        insertDef,
                        "named window 'MyWindow' module 'DEF'",
                        new[] { deployedAbc.DeploymentId });
                });
        }

        [Test]
        public void DeployAfterPathModuleUndeployedThrowsPrecondition()
        {
            var configuration = NewConfiguration();
            WithRuntime(
                configuration,
                runtime => {
                    var parent = Compile("@public create variable string somevariable = 'a'", configuration);
                    var deployedParent = runtime.DeploymentService.Deploy(parent);
                    var compiled = CompileOnRuntime(
                        "select somevariable from SupportBean",
                        configuration,
                        runtime);
                    runtime.DeploymentService.Undeploy(deployedParent.DeploymentId);

                    AssertPrecondition(runtime, compiled, "variable 'somevariable'", new string[0]);
                });
        }

        [Test]
        public void DeployWithInlinedClassOfOtherNamespaceDeployedThrowsPrecondition()
        {
            var configuration = NewConfiguration();
            var ns1 = NamespaceGenerator.Create();
            var ns2 = NamespaceGenerator.Create();
            var create1 = SINGLE_ROW_CLASS.Replace("%NAMESPACE%", ns1).Replace("%BEHAVIOR%", "return -1;");
            var create2 = SINGLE_ROW_CLASS.Replace("%NAMESPACE%", ns2).Replace("%BEHAVIOR%", "return a*b;");

            var stale = Compile(create1, configuration);
            var deployedCompile = Compile(create2, configuration);
            var query = Compile($"select {ns1}.MyClass.Multiply(IntPrimitive, IntPrimitive) as c from SupportBean", configuration, stale);

            WithRuntime(
                configuration,
                runtime => {
                    var deployed = runtime.DeploymentService.Deploy(deployedCompile);
                    AssertPrecondition(
                        runtime,
                        query,
                        $"application-inlined class '{ns1}.MyClass'",
                        new[] { deployed.DeploymentId });
                });
        }

        [Test]
        [TestCase(0)]
        [TestCase(1)]
        public void RolloutWithMissingPathObjectThrowsPreconditionWithItemNumber(int usingItem)
        {
            var configuration = NewConfiguration();
            var parent = Compile("@public create schema MyEvent(x int)", configuration);
            var uses = Compile("select * from MyEvent", configuration, parent);
            var plain = Compile("select * from SupportBean", configuration);

            var items = usingItem == 0
                ? new[] { new EPDeploymentRolloutCompiled(uses), new EPDeploymentRolloutCompiled(plain) }
                : new[] { new EPDeploymentRolloutCompiled(plain), new EPDeploymentRolloutCompiled(uses) };

            WithRuntime(
                configuration,
                runtime => {
                    var exception = Assert.Throws<EPDeployPreconditionException>(
                        () => runtime.DeploymentService.Rollout(items));
                    Assert.That(exception.Message, Is.EqualTo(PRECONDITION + "event type 'MyEvent' cannot be found"));
                    Assert.That(exception.RolloutItemNumber, Is.EqualTo(usingItem));
                    Assert.That(runtime.DeploymentService.Deployments, Is.Empty);
                });
        }

        [Test]
        public void RolloutWithItemUsingEarlierItemObjectDeploys()
        {
            var configuration = NewConfiguration();
            var parent = Compile("@public create constant variable int basevar = 5", configuration);
            var uses = Compile("@name('s0') select basevar as c from SupportBean", configuration, parent);

            WithRuntime(
                configuration,
                runtime => {
                    var rollout = runtime.DeploymentService.Rollout(
                        new[] { new EPDeploymentRolloutCompiled(parent), new EPDeploymentRolloutCompiled(uses) });
                    Assert.That(runtime.DeploymentService.Deployments.Length, Is.EqualTo(2));

                    var variableDeployment = rollout.Items[0].Deployment;
                    var statementDeployment = rollout.Items[1].Deployment;
                    var consumed = runtime.DeploymentService.GetDeploymentDependenciesConsumed(
                        statementDeployment.DeploymentId);
                    Assert.That(
                        consumed.Dependencies.Select(_ => _.DeploymentId),
                        Does.Contain(variableDeployment.DeploymentId));

                    var output = Listen(statementDeployment);
                    runtime.EventService.SendEventBean(new SupportBean("E1", 1), "SupportBean");
                    Assert.That(output, Is.EqualTo(new[] { "5" }));
                });
        }

        [Test]
        [TestCase(false)]
        [TestCase(true)]
        public void DeployAgainstOtherCompileOfPathModuleIsRefused(bool named)
        {
            var configuration = NewConfiguration();
            var ns = NamespaceGenerator.Create();
            var prefix = named ? "module clazz;\n" : "@name('clazz') ";
            var createStale = prefix + SINGLE_ROW_CLASS.Replace("%NAMESPACE%", ns).Replace("%BEHAVIOR%", "return -1;");
            var createReal = prefix + SINGLE_ROW_CLASS.Replace("%NAMESPACE%", ns).Replace("%BEHAVIOR%", "return a*b;");
            const string select = "@name('s0') select multiply(IntPrimitive, IntPrimitive) as c from SupportBean";

            var stale = Compile(createStale, configuration);
            var staleSelect = Compile(select, configuration, stale);
            var real = Compile(createReal, configuration);

            WithRuntime(
                configuration,
                runtime => {
                    runtime.DeploymentService.Deploy(real);
                    var before = runtime.DeploymentService.Deployments;

                    var exception = Assert.Throws<EPDeployException>(
                        () => runtime.DeploymentService.Deploy(staleSelect));
                    var chain = MessageChain(exception);
                    Assert.That(chain, Does.Contain("compiled against a different compile of a module on its path"));
                    if (named) {
                        Assert.That(chain, Does.Contain("clazz"));
                    }
                    else {
                        Assert.That(AssemblyNames(stale).Any(_ => chain.Contains(_)), Is.True, "no assembly named");
                    }

                    Assert.That(runtime.DeploymentService.Deployments, Is.EquivalentTo(before));

                    var recompiled = CompileOnRuntime(select, configuration, runtime);
                    var deployment = runtime.DeploymentService.Deploy(recompiled);
                    var output = Listen(deployment);
                    runtime.EventService.SendEventBean(new SupportBean("E1", 3), "SupportBean");
                    Assert.That(output, Is.EqualTo(new[] { "9" }));
                });
        }

        [Test]
        [TestCase(false)]
        [TestCase(true)]
        public void RefusedDeployLeavesNothingAndDeploysOnceDependencyDeployed(bool rollout)
        {
            var configuration = NewConfiguration();
            var parent = Compile(
                "@public create window MyWin#keepall as SupportBean;\n" +
                "insert into MyWin select * from SupportBean;\n",
                configuration);
            var uses = Compile("@name('s0') select TheString as c from MyWin", configuration, parent);
            var plain = Compile("select * from SupportBean", configuration);

            WithRuntime(
                configuration,
                runtime => {
                    var before = runtime.DeploymentService.Deployments;
                    EPDeployment usesDeployment;
                    if (rollout) {
                        var items = new[] { new EPDeploymentRolloutCompiled(uses), new EPDeploymentRolloutCompiled(plain) };
                        Assert.Throws<EPDeployPreconditionException>(() => runtime.DeploymentService.Rollout(items));
                        Assert.That(runtime.DeploymentService.Deployments, Is.EquivalentTo(before));

                        runtime.DeploymentService.Deploy(parent);
                        usesDeployment = runtime.DeploymentService.Rollout(items).Items[0].Deployment;
                    }
                    else {
                        AssertPrecondition(runtime, uses, "named window 'MyWin'", before);

                        runtime.DeploymentService.Deploy(parent);
                        usesDeployment = runtime.DeploymentService.Deploy(uses);
                    }

                    var output = Listen(usesDeployment);
                    runtime.EventService.SendEventBean(new SupportBean("E1", 1), "SupportBean");
                    Assert.That(output, Is.EqualTo(new[] { "E1" }));
                });
        }

        [Test]
        public void DeployWithUndeployedIndexOfDeployedInfraThrowsPrecondition()
        {
            var configuration = NewConfiguration();
            WithRuntime(
                configuration,
                runtime => {
                    // table
                    var table = Compile(
                        "@public create table MyTable(col1 string primary key, col2 string)",
                        configuration);
                    var deployedTable = runtime.DeploymentService.Deploy(table);
                    var tableIndex = CompileOnRuntime(
                        "create index MyIndexForTable on MyTable(col2)",
                        configuration,
                        runtime);
                    foreach (var epl in new[] {
                                 "select * from SupportBean as sb, MyTable as mt where mt.col2 = sb.TheString",
                                 "select * from SupportBean as sb where exists (select * from MyTable as mt where mt.col2 = sb.TheString)"
                             }) {
                        var compiled = CompileOnRuntime(epl, configuration, runtime, tableIndex);
                        AssertPrecondition(
                            runtime,
                            compiled,
                            "index 'MyIndexForTable'",
                            new[] { deployedTable.DeploymentId });
                    }

                    runtime.DeploymentService.Undeploy(deployedTable.DeploymentId);

                    // named window
                    var window = Compile("@public create window MyWindow#keepall as SupportBean", configuration);
                    var deployedWindow = runtime.DeploymentService.Deploy(window);
                    var windowIndex = CompileOnRuntime(
                        "create index MyIndexForNW on MyWindow(IntPrimitive)",
                        configuration,
                        runtime);
                    var update = CompileOnRuntime(
                        "on SupportBean_S0 as sb update MyWindow as mw set TheString='a' where sb.Id = mw.IntPrimitive",
                        configuration,
                        runtime,
                        windowIndex);
                    AssertPrecondition(
                        runtime,
                        update,
                        "index 'MyIndexForNW'",
                        new[] { deployedWindow.DeploymentId });
                });
        }
    }

    /// <summary>
    /// A scripting engine for the default "js" dialect, so that a script compiles without a real engine.
    /// </summary>
    public class SupportStubScriptingEngine : ScriptingEngine
    {
        public string Language => "Stub";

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
            return _ => 0d;
        }

        public void Verify(ExpressionScriptProvided script)
        {
        }
    }
}
