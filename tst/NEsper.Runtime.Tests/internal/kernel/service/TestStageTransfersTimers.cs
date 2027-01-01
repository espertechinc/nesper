using System;
using System.Collections.Generic;
using System.Linq;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.@internal.support;
using com.espertech.esper.compiler.client;
using com.espertech.esper.runtime.client;
using com.espertech.esper.runtime.client.stage;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
    /// <summary>
    /// Moving a deployment that has running timers into a stage and back. The internal timer is off: each test
    /// sets the runtime's clock and the stage's clock itself.
    /// </summary>
    [TestFixture]
    public class TestStageTransfersTimers
    {
        private const long SECOND = 1000;
        private const long HOUR = 3600 * SECOND;

        // the event that starts a partition, and an event that a partition counts
        private const string START = "S";
        private const string COUNTED = "C";

        private readonly List<EPRuntime> _runtimes = new List<EPRuntime>();

        [TearDown]
        public void DestroyRuntimes()
        {
            foreach (var runtime in _runtimes) {
                try {
                    runtime.Destroy();
                }
                catch (Exception ex) {
                    TestContext.Out.WriteLine("destroy failed: " + ex);
                }
            }

            _runtimes.Clear();
        }

        [Test]
        public void StagingARunningEndAfterPartitionSucceeds()
        {
            var fixture = MakeFixture();
            var (deploymentId, output) = DeployHourContext(fixture, "Hour");
            StartPartition(fixture.Runtime.EventService);

            AssertStages(fixture, deploymentId);

            Assert.That(
                fixture.Stage.DeploymentService.GetDeployment(deploymentId),
                Is.Not.Null,
                "deployment in the stage");
            Assert.That(
                fixture.Runtime.DeploymentService.GetDeployment(deploymentId),
                Is.Null,
                "deployment in the runtime");

            fixture.Stage.EventService.AdvanceTime(HOUR - 1);
            Assert.That(output, Is.Empty, "output just before the hour");
            fixture.Stage.EventService.AdvanceTime(HOUR);
            Assert.That(output, Is.EqualTo(new[] { "c=1" }), "output at the hour");
            fixture.Stage.EventService.AdvanceTime(3 * HOUR);
            Assert.That(output, Is.EqualTo(new[] { "c=1" }), "output after the hour");
        }

        public enum TimerKind
        {
            ContextStartAfterEndAfter,
            ContextStartAndEndAtATime,
            ContextEndOnTimerPattern,
            ContextInitiatedTerminatedAfter,
            TimeWindow,
            TimeBatch,
            PatternTimerInterval,
            PatternEveryFollowedByTimerInterval,
            OutputSnapshotEvery
        }

        [Test]
        public void StagingKeepsEachKindOfTimerRunning([Values] TimerKind kind)
        {
            var scenario = ScenarioFor(kind);
            var staged = MakeFixture();
            var reference = MakeRuntime();
            var now = 0L;

            var stagedDeployment = Deploy(staged.Runtime, staged.Configuration, scenario.Epl);
            var referenceDeployment = Deploy(reference.Runtime, reference.Configuration, scenario.Epl);
            var stagedOutput = new List<string>();
            var referenceOutput = new List<string>();
            Listen(stagedDeployment, "s0", row => stagedOutput.Add("at " + now + ": " + row));
            Listen(referenceDeployment, "s0", row => referenceOutput.Add("at " + now + ": " + row));

            foreach (var theString in scenario.SentBeforeStaging) {
                Send(staged.Runtime.EventService, theString);
                Send(reference.Runtime.EventService, theString);
            }

            AssertStages(staged, stagedDeployment.DeploymentId);
            var outputsAtStaging = stagedOutput.Count;

            for (var second = 1; second <= scenario.RunSeconds; second++) {
                now = second * SECOND;
                staged.Runtime.EventService.AdvanceTime(now);
                staged.Stage.EventService.AdvanceTime(now);
                reference.Runtime.EventService.AdvanceTime(now);

                if (scenario.SentAfterStaging.TryGetValue(second, out var theString)) {
                    Send(staged.Stage.EventService, theString);
                    Send(reference.Runtime.EventService, theString);
                }
            }

            Assert.That(referenceOutput.Count, Is.GreaterThan(outputsAtStaging), "outputs caused by the timer");
            Assert.That(stagedOutput, Is.EqualTo(referenceOutput), "outputs of the staged deployment");
        }

        public enum Owners
        {
            ThreeStatements,
            OnePatternStatement
        }

        [Test]
        public void StagingMovesSeveralTimersDueAtTheSameAndAtDifferentTimes([Values] Owners owners)
        {
            var three = owners == Owners.ThreeStatements;
            var epl = three
                ? "@name('s0') select * from pattern[timer:interval(10 seconds)];\n" +
                  "@name('s1') select * from pattern[timer:interval(10 seconds)];\n" +
                  "@name('s2') select * from pattern[timer:interval(15 seconds)];\n"
                : "@name('s0') select a.TheString as id from pattern[every a=SupportBean -> timer:interval(10 seconds)];\n";
            var names = three ? new[] { "s0", "s1", "s2" } : new[] { "s0" };
            var dueFirst = three ? new[] { "s0 ", "s1 " } : new[] { "s0 id=A", "s0 id=B" };
            var dueLater = three ? "s2 " : "s0 id=C";

            var fixture = MakeFixture();
            var reference = MakeRuntime();
            var output = new List<string>();
            var referenceOutput = new List<string>();
            var deploymentId = DeploySeveral(fixture, epl, names, output);
            DeploySeveral(reference, epl, names, referenceOutput);

            foreach (var each in new[] { fixture, reference }) {
                if (!three) {
                    Send(each.Runtime.EventService, "A");
                    Send(each.Runtime.EventService, "B");
                }

                each.Runtime.EventService.AdvanceTime(5 * SECOND);
                if (!three) {
                    Send(each.Runtime.EventService, "C");
                }
            }

            AssertStages(fixture, deploymentId);

            fixture.Runtime.EventService.AdvanceTime(60 * SECOND);
            Assert.That(output, Is.Empty, "output while the runtime's clock advances");

            fixture.Stage.EventService.AdvanceTime(10 * SECOND - 1);
            Assert.That(output, Is.Empty, "output just before the first due time");
            fixture.Stage.EventService.AdvanceTime(10 * SECOND);
            Assert.That(output, Is.EquivalentTo(dueFirst), "output at the first due time");

            reference.Runtime.EventService.AdvanceTime(10 * SECOND);
            Assert.That(output, Is.EqualTo(referenceOutput), "order of the timers due at the same time");

            fixture.Stage.EventService.AdvanceTime(15 * SECOND - 1);
            Assert.That(output, Has.Count.EqualTo(2), "output just before the later due time");
            fixture.Stage.EventService.AdvanceTime(15 * SECOND);
            Assert.That(output, Is.EquivalentTo(dueFirst.Append(dueLater)), "output at the later due time");
            fixture.Stage.EventService.AdvanceTime(HOUR);
            Assert.That(output, Is.EquivalentTo(dueFirst.Append(dueLater)), "output well past the due times");
        }

        [Test]
        public void StagedTimerFollowsOnlyTheStageClock()
        {
            var fixture = MakeFixture();
            var (deploymentId, output) = DeployHourContext(fixture, "Hour");
            StartPartition(fixture.Runtime.EventService);

            AssertStages(fixture, deploymentId);

            fixture.Runtime.EventService.AdvanceTime(3 * HOUR);
            Assert.That(output, Is.Empty, "output while the runtime's clock advances");
            fixture.Stage.EventService.AdvanceTime(HOUR - 1);
            Assert.That(output, Is.Empty, "output just before the hour on the stage's clock");
            fixture.Stage.EventService.AdvanceTime(HOUR);
            Assert.That(output, Is.EqualTo(new[] { "c=1" }), "output at the hour on the stage's clock");
            fixture.Stage.EventService.AdvanceTime(3 * HOUR);
            Assert.That(output, Is.EqualTo(new[] { "c=1" }), "output after the hour");
        }

        [Test]
        public void TimerAlreadyDueOnTheStageClockFiresAtItsNextAdvance()
        {
            var fixture = MakeFixture();
            var (deploymentId, output) = DeployHourContext(fixture, "Hour");
            StartPartition(fixture.Runtime.EventService);
            fixture.Stage.EventService.AdvanceTime(2 * HOUR);

            AssertStages(fixture, deploymentId);
            Assert.That(output, Is.Empty, "output before the stage's clock is advanced");

            fixture.Stage.EventService.AdvanceTime(2 * HOUR + 1);
            Assert.That(output, Is.EqualTo(new[] { "c=1" }), "output at the next advance of the stage's clock");

            fixture.Runtime.EventService.AdvanceTime(4 * HOUR);
            fixture.Stage.EventService.AdvanceTime(4 * HOUR);
            Assert.That(output, Is.EqualTo(new[] { "c=1" }), "output afterwards");
        }

        public enum StartedIn
        {
            RuntimeBeforeStaging,
            Stage
        }

        [Test]
        public void UnstagedTimerFollowsOnlyTheRuntimeClock([Values] StartedIn startedIn)
        {
            var fixture = MakeFixture();
            var (deploymentId, output) = DeployHourContext(fixture, "Hour");
            if (startedIn == StartedIn.RuntimeBeforeStaging) {
                StartPartition(fixture.Runtime.EventService);
            }

            AssertStages(fixture, deploymentId);
            if (startedIn == StartedIn.Stage) {
                StartPartition(fixture.Stage.EventService);
            }

            Assert.That(() => fixture.Stage.Unstage(new[] { deploymentId }), Throws.Nothing, "unstaging");

            Assert.That(
                fixture.Runtime.DeploymentService.GetDeployment(deploymentId),
                Is.Not.Null,
                "deployment in the runtime");
            Assert.That(
                fixture.Stage.DeploymentService.GetDeployment(deploymentId),
                Is.Null,
                "deployment in the stage");

            fixture.Stage.EventService.AdvanceTime(3 * HOUR);
            Assert.That(output, Is.Empty, "output while the stage's clock advances");
            fixture.Runtime.EventService.AdvanceTime(HOUR - 1);
            Assert.That(output, Is.Empty, "output just before the hour on the runtime's clock");
            fixture.Runtime.EventService.AdvanceTime(HOUR);
            Assert.That(output, Is.EqualTo(new[] { "c=1" }), "output at the hour on the runtime's clock");
            fixture.Runtime.EventService.AdvanceTime(3 * HOUR);
            Assert.That(output, Is.EqualTo(new[] { "c=1" }), "output after the hour");
        }

        [Test]
        public void StagingLeavesTheTimersOfOtherDeploymentsInTheRuntime()
        {
            var fixture = MakeFixture();
            var (movedId, moved) = DeployHourContext(fixture, "Moved");
            var (_, left) = DeployHourContext(fixture, "Left");
            StartPartition(fixture.Runtime.EventService);

            AssertStages(fixture, movedId);

            fixture.Stage.EventService.AdvanceTime(3 * HOUR);
            Assert.That(moved, Is.EqualTo(new[] { "c=1" }), "staged deployment, stage's clock past the hour");
            Assert.That(left, Is.Empty, "other deployment, stage's clock past the hour");
            fixture.Runtime.EventService.AdvanceTime(HOUR - 1);
            Assert.That(left, Is.Empty, "other deployment, just before the hour on the runtime's clock");
            fixture.Runtime.EventService.AdvanceTime(HOUR);
            Assert.That(left, Is.EqualTo(new[] { "c=1" }), "other deployment, at the hour on the runtime's clock");
            fixture.Runtime.EventService.AdvanceTime(3 * HOUR);
            Assert.That(left, Is.EqualTo(new[] { "c=1" }), "other deployment, after the hour");
            Assert.That(moved, Is.EqualTo(new[] { "c=1" }), "staged deployment, after the runtime's clock");
        }

        private class Fixture
        {
            public Configuration Configuration;
            public EPRuntime Runtime;
            public EPStage Stage;
        }

        private class Scenario
        {
            public string Epl;
            public int RunSeconds;
            public string[] SentBeforeStaging = new string[0];

            // by the second at which the event is sent
            public Dictionary<int, string> SentAfterStaging = new Dictionary<int, string>();
        }

        private static Scenario ScenarioFor(TimerKind kind)
        {
            const string COUNT =
                "@name('s0') context Ctx select count(*) as c from SupportBean(TheString='C') " +
                "output snapshot when terminated;\n";

            switch (kind) {
                case TimerKind.ContextStartAfterEndAfter:
                    return new Scenario {
                        Epl = "create context Ctx start after 10 seconds end after 20 seconds;\n" + COUNT,
                        RunSeconds = 65,
                        SentAfterStaging = { { 12, COUNTED } }
                    };
                case TimerKind.ContextStartAndEndAtATime:
                    return new Scenario {
                        Epl = "create context Ctx start (*, *, *, *, *, 10) end (*, *, *, *, *, 30);\n" + COUNT,
                        RunSeconds = 95,
                        SentAfterStaging = { { 12, COUNTED } }
                    };
                case TimerKind.ContextEndOnTimerPattern:
                    return new Scenario {
                        Epl = "create context Ctx start SupportBean(TheString='S') " +
                              "end pattern [timer:interval(10 seconds)];\n" + COUNT,
                        RunSeconds = 25,
                        SentBeforeStaging = new[] { START, COUNTED }
                    };
                case TimerKind.ContextInitiatedTerminatedAfter:
                    return new Scenario {
                        Epl = "create context Ctx initiated by SupportBean(TheString='S') " +
                              "terminated after 10 seconds;\n" + COUNT,
                        RunSeconds = 25,
                        SentBeforeStaging = new[] { START, COUNTED }
                    };
                case TimerKind.TimeWindow:
                    return new Scenario {
                        Epl = "@name('s0') select irstream TheString from SupportBean#time(10 seconds);\n",
                        RunSeconds = 25,
                        SentBeforeStaging = new[] { "E1" },
                        SentAfterStaging = { { 3, "E2" } }
                    };
                case TimerKind.TimeBatch:
                    return new Scenario {
                        Epl = "@name('s0') select irstream TheString from SupportBean#time_batch(10 seconds);\n",
                        RunSeconds = 35,
                        SentBeforeStaging = new[] { "E1" },
                        SentAfterStaging = { { 13, "E2" } }
                    };
                case TimerKind.PatternTimerInterval:
                    return new Scenario {
                        Epl = "@name('s0') select * from pattern[timer:interval(10 seconds)];\n",
                        RunSeconds = 25
                    };
                case TimerKind.PatternEveryFollowedByTimerInterval:
                    return new Scenario {
                        Epl = "@name('s0') select a.TheString as id " +
                              "from pattern[every a=SupportBean -> timer:interval(10 seconds)];\n",
                        RunSeconds = 25,
                        SentBeforeStaging = new[] { "E1" },
                        SentAfterStaging = { { 3, "E2" } }
                    };
                case TimerKind.OutputSnapshotEvery:
                    return new Scenario {
                        Epl = "@name('s0') select count(*) as c from SupportBean output snapshot every 10 seconds;\n",
                        RunSeconds = 35,
                        SentBeforeStaging = new[] { "E1" },
                        SentAfterStaging = { { 13, "E2" } }
                    };
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
            }
        }

        /// <summary>
        /// A runtime and a stage of it, both with their clocks at zero.
        /// </summary>
        private Fixture MakeFixture()
        {
            var fixture = MakeRuntime();
            fixture.Stage = fixture.Runtime.StageService.GetStage("stage");
            fixture.Stage.EventService.AdvanceTime(0);
            return fixture;
        }

        private Fixture MakeRuntime()
        {
            var configuration = new Configuration();
            configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            configuration.Common.AddEventType(typeof(SupportBean));

            var runtime = EPRuntimeProvider.GetRuntime("stage-timers-" + Guid.NewGuid(), configuration);
            _runtimes.Add(runtime);
            runtime.EventService.AdvanceTime(0);
            return new Fixture { Configuration = configuration, Runtime = runtime };
        }

        private static EPDeployment Deploy(
            EPRuntime runtime,
            Configuration configuration,
            string epl)
        {
            var compiled = EPCompilerProvider.Compiler.Compile(epl, new CompilerArguments(configuration));
            return runtime.DeploymentService.Deploy(compiled);
        }

        /// <summary>
        /// A context that starts on an S event and ends after an hour, with a statement that outputs the number
        /// of events counted when the partition ends.
        /// </summary>
        private static (string, List<string>) DeployHourContext(
            Fixture fixture,
            string suffix)
        {
            var epl =
                "create context Ctx" + suffix + " start SupportBean(TheString='S') end after 1 hour;\n" +
                "@name('s0') context Ctx" + suffix + " select count(*) as c from SupportBean(TheString='C') " +
                "output snapshot when terminated;\n";
            var deployment = Deploy(fixture.Runtime, fixture.Configuration, epl);
            var output = new List<string>();
            Listen(deployment, "s0", output.Add);
            return (deployment.DeploymentId, output);
        }

        private static string DeploySeveral(
            Fixture fixture,
            string epl,
            string[] names,
            List<string> output)
        {
            var deployment = Deploy(fixture.Runtime, fixture.Configuration, epl);
            foreach (var name in names) {
                // one entry per row: a statement delivers all the rows of one clock advance in a single call
                var statement = deployment.Statements.Single(_ => _.Name == name);
                statement.Events += (
                    sender,
                    args) => output.AddRange(args.NewEvents.Select(row => name + " " + Render(new[] { row })));
            }

            return deployment.DeploymentId;
        }

        /// <summary>
        /// Calls back once for each delivery, with the new rows and, if there are any, the old rows.
        /// </summary>
        private static void Listen(
            EPDeployment deployment,
            string statementName,
            Action<string> onOutput)
        {
            var statement = deployment.Statements.Single(_ => _.Name == statementName);
            statement.Events += (
                sender,
                args) => {
                var row = Render(args.NewEvents);
                if (args.OldEvents != null && args.OldEvents.Length > 0) {
                    row += " removed " + Render(args.OldEvents);
                }

                onOutput(row);
            };
        }

        private static string Render(EventBean[] events)
        {
            if (events == null) {
                return "";
            }

            return string.Join(
                "; ",
                events.Select(
                    theEvent => string.Join(
                        ",",
                        theEvent.EventType.PropertyNames.Select(name => name + "=" + theEvent.Get(name)))));
        }

        private static void StartPartition(EPEventService eventService)
        {
            Send(eventService, START);
            Send(eventService, COUNTED);
        }

        private static void Send(
            EPEventService eventService,
            string theString)
        {
            eventService.SendEventBean(new SupportBean(theString, 0), "SupportBean");
        }

        private static void AssertStages(
            Fixture fixture,
            string deploymentId)
        {
            Assert.That(() => fixture.Stage.Stage(new[] { deploymentId }), Throws.Nothing, "staging");
        }
    }
}
