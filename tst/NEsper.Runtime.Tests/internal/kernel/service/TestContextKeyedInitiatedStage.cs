using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.client.hook.exception;
using com.espertech.esper.compiler.client;
using com.espertech.esper.runtime.client;
using com.espertech.esper.runtime.client.stage;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
    /// <summary>
    /// Moving a deployment that has a "partition by ... initiated by" context to a stage and back, where the
    /// context's filters follow the deployment and it works there as it did in the runtime.
    /// </summary>
    [TestFixture]
    public class TestContextKeyedInitiatedStage
    {
        public enum Form
        {
            OneConditionFirst,
            OneConditionLast,
            TwoConditions,
            NoEnding,
            OtherOrder,
            OneTypeTwice,
            MoreConditions,
            PartitionByOnly,
            ConditionPerItemInOrder
        }

        private const string KEY = "a";

        private EPRuntime _runtime;
        private EPStage _stage;
        private string _deploymentId;
        private List<string> _outputs;
        private int _lastId;
        private int _lastKey;

        [SetUp]
        public void SetUp()
        {
            _outputs = new List<string>();
            _lastId = 0;
            _lastKey = 0;
        }

        [TearDown]
        public void TearDown()
        {
            if (_runtime != null) {
                SupportKeyedStageExceptionHandlerFactory.Remove(_runtime.URI);
                _runtime.Destroy();
                _runtime = null;
            }
        }

        // --- tests

        [Test]
        [TestCase(Form.OneConditionFirst)]
        [TestCase(Form.OneConditionLast)]
        [TestCase(Form.TwoConditions)]
        [TestCase(Form.NoEnding)]
        public void MoveBeforeAnyPartitionStarts(Form form)
        {
            Deploy(form);

            MoveToStage();

            Check(form, Staged, Runtime);
        }

        [Test]
        [TestCase(Form.OneConditionFirst)]
        [TestCase(Form.OneConditionLast)]
        [TestCase(Form.TwoConditions)]
        [TestCase(Form.NoEnding)]
        public void MoveWhilePartitionsRun(Form form)
        {
            var keys = new[] { "a", "b" };
            var ending = HasEnding(form);
            Deploy(form);
            foreach (var key in keys) {
                Expect(Runtime, "M", key, 1, 1);
                Expect(Runtime, "X", key, 0, 1);
            }

            MoveToStage();

            foreach (var key in keys) {
                Expect(Runtime, "X", key, 0, 0);
            }

            if (ending) {
                foreach (var key in keys) {
                    Expect(Runtime, "B", key, 0, 0);
                }
            }

            foreach (var key in keys) {
                Expect(Staged, "X", key, 0, 2);
            }

            if (ending) {
                foreach (var key in keys) {
                    Expect(Staged, "B", key, 0, 0);
                }

                foreach (var key in keys) {
                    Expect(Staged, "X", key, 0, 0);
                }
            }

            Check(form, Staged, Runtime);
        }

        [Test]
        [TestCase(Form.OneConditionFirst, false)]
        [TestCase(Form.OneConditionFirst, true)]
        [TestCase(Form.OneConditionLast, false)]
        [TestCase(Form.OneConditionLast, true)]
        [TestCase(Form.TwoConditions, false)]
        [TestCase(Form.TwoConditions, true)]
        [TestCase(Form.NoEnding, false)]
        [TestCase(Form.NoEnding, true)]
        [TestCase(Form.OtherOrder, false)]
        [TestCase(Form.OtherOrder, true)]
        [TestCase(Form.OneTypeTwice, false)]
        [TestCase(Form.OneTypeTwice, true)]
        [TestCase(Form.MoreConditions, false)]
        [TestCase(Form.MoreConditions, true)]
        public void MoveBackAndForth(
            Form form,
            bool partitionRunning)
        {
            var type = form == Form.MoreConditions ? "M" : "X";
            var first = type == "M" ? 2 : 1;
            var ending = HasEnding(form);
            Deploy(form);
            if (partitionRunning) {
                Expect(Runtime, "M", KEY, 1, 1);
            }

            for (var move = 0; move < 4; move++) {
                var toStage = move % 2 == 0;
                if (toStage) {
                    MoveToStage();
                }
                else {
                    MoveToRuntime();
                }

                var active = toStage ? Staged : Runtime;
                var other = toStage ? Runtime : Staged;
                if (!partitionRunning) {
                    Check(form, active, other);
                    continue;
                }

                Expect(other, type, KEY, 1, 0);
                if (ending) {
                    Expect(other, "B", KEY, 0, 0);
                }

                Expect(active, type, KEY, 1, first + move);
            }

            if (partitionRunning && ending) {
                Expect(Runtime, "B", KEY, 0, 0);
                var startsAnother = Conditions(form).Any(_ => _.Type == type);
                Expect(Runtime, type, KEY, 1, startsAnother ? 1 : 0);
            }
        }

        [Test]
        [TestCase(Form.OneConditionFirst)]
        [TestCase(Form.OtherOrder)]
        [TestCase(Form.OneTypeTwice)]
        [TestCase(Form.MoreConditions)]
        public void UndeployAfterMovesLeavesNothing(Form form)
        {
            Deploy(form);
            MoveToStage();
            MoveToRuntime();
            MoveToStage();
            Expect(Staged, "M", KEY, 1, 1);
            MoveToRuntime();

            Undeploy();

            foreach (var events in new[] { Runtime, Staged }) {
                Expect(events, "M", KEY, 1, 0);
                Expect(events, "M", KEY, 2, 0);
                Expect(events, "N", KEY, 0, 0);
                Expect(events, "X", KEY, 0, 0);
                Expect(events, "B", KEY, 0, 0);
            }
        }

        [Test]
        [TestCase(false)]
        [TestCase(true)]
        public void ConditionsInAnotherOrderMoveWithTheDeployment(bool partitionRunning)
        {
            Deploy(Form.OtherOrder);
            if (partitionRunning) {
                Expect(Runtime, "M", KEY, 0, 1);
                Expect(Runtime, "X", KEY, 0, 1);
            }

            MoveToStage();
            if (partitionRunning) {
                Expect(Staged, "X", KEY, 0, 2);
            }

            Check(Form.OtherOrder, Staged, Runtime);
            MoveToRuntime();
            Check(Form.OtherOrder, Runtime, Staged);
        }

        [Test]
        [TestCase(Form.OneTypeTwice, false)]
        [TestCase(Form.OneTypeTwice, true)]
        [TestCase(Form.MoreConditions, false)]
        [TestCase(Form.MoreConditions, true)]
        public void EveryConditionOnOneTypeMovesWithTheDeployment(
            Form form,
            bool partitionRunning)
        {
            Deploy(form);
            if (partitionRunning) {
                Expect(Runtime, "M", KEY, 1, 1);
            }

            MoveToStage();
            if (partitionRunning) {
                Expect(Staged, "M", KEY, 1, 2);
            }

            Check(form, Staged, Runtime);
            MoveToRuntime();
            Check(form, Runtime, Staged);
        }

        [Test]
        [TestCase(Form.OneConditionFirst, false)]
        [TestCase(Form.OneConditionFirst, true)]
        [TestCase(Form.OtherOrder, false)]
        [TestCase(Form.OtherOrder, true)]
        [TestCase(Form.OneTypeTwice, false)]
        [TestCase(Form.OneTypeTwice, true)]
        [TestCase(Form.MoreConditions, false)]
        [TestCase(Form.MoreConditions, true)]
        public void MoveAsTheInnerContext(
            Form form,
            bool partitionRunning)
        {
            const int outerPartitions = 2;
            Deploy(
                form,
                "create context Ctx " +
                "context EachOuter initiated by O terminated by Q, " +
                "context EachInner " + Declaration(form));
            for (var i = 0; i < outerPartitions; i++) {
                Expect(Runtime, "O", KEY, 0, 0);
            }

            MoveNestedAndBack(form, partitionRunning, outerPartitions);
        }

        [Test]
        [TestCase(Form.OneConditionFirst, false)]
        [TestCase(Form.OneConditionFirst, true)]
        [TestCase(Form.OtherOrder, false)]
        [TestCase(Form.OtherOrder, true)]
        [TestCase(Form.OneTypeTwice, false)]
        [TestCase(Form.OneTypeTwice, true)]
        [TestCase(Form.MoreConditions, false)]
        [TestCase(Form.MoreConditions, true)]
        public void MoveAsTheOuterContext(
            Form form,
            bool partitionRunning)
        {
            Deploy(
                form,
                "create context Ctx " +
                "context EachOuter " + Declaration(form) + ", " +
                "context EachInner start @now end Q");

            MoveNestedAndBack(form, partitionRunning, 1);
        }

        [Test]
        [TestCase(Form.PartitionByOnly, false)]
        [TestCase(Form.PartitionByOnly, true)]
        [TestCase(Form.ConditionPerItemInOrder, false)]
        [TestCase(Form.ConditionPerItemInOrder, true)]
        public void FormsThatMoveTodayStillMove(
            Form form,
            bool partitionRunning)
        {
            Deploy(form);
            if (partitionRunning) {
                Expect(Runtime, "M", KEY, 0, 1);
                Expect(Runtime, "X", KEY, 0, 1);
            }

            MoveToStage();
            if (partitionRunning) {
                Expect(Staged, "X", KEY, 0, 2);
            }

            Check(form, Staged, Runtime);
            MoveToRuntime();
            Check(form, Runtime, Staged);
        }

        // --- the forms

        private static string Declaration(Form form)
        {
            const string threeFromM = "partition by K from M, K from X, K from N";
            const string threeFromX = "partition by K from X, K from N, K from M";
            const string twiceOnM = " initiated by M(P=1), M(P=2) terminated by B";

            switch (form) {
                case Form.OneConditionFirst:
                    return threeFromM + " initiated by M terminated by B";

                case Form.OneConditionLast:
                    return threeFromX + " initiated by M terminated by B";

                case Form.TwoConditions:
                    return threeFromM + " initiated by M, N terminated by B";

                case Form.NoEnding:
                    return threeFromM + " initiated by M";

                case Form.OtherOrder:
                    return threeFromX + " initiated by M, X, N terminated by B";

                case Form.OneTypeTwice:
                    return "partition by K from M, K from X" + twiceOnM;

                case Form.MoreConditions:
                    return "partition by K from M" + twiceOnM;

                case Form.PartitionByOnly:
                    return threeFromM + " terminated by B";

                case Form.ConditionPerItemInOrder:
                    return threeFromM + " initiated by M, X, N terminated by B";

                default:
                    throw new ArgumentOutOfRangeException(nameof(form));
            }
        }

        private static string[] ItemTypes(Form form)
        {
            switch (form) {
                case Form.OneTypeTwice:
                    return new[] { "M", "X" };

                case Form.MoreConditions:
                    return new[] { "M" };

                default:
                    return new[] { "M", "X", "N" };
            }
        }

        /// <summary>
        /// The events that start a partition.  Without "initiated by", every event of an item type does.
        /// </summary>
        private static (string Type, int P)[] Conditions(Form form)
        {
            switch (form) {
                case Form.OneConditionFirst:
                case Form.OneConditionLast:
                case Form.NoEnding:
                    return new[] { ("M", 1) };

                case Form.TwoConditions:
                    return new[] { ("M", 1), ("N", 0) };

                case Form.OneTypeTwice:
                case Form.MoreConditions:
                    return new[] { ("M", 1), ("M", 2) };

                default:
                    return new[] { ("M", 1), ("X", 0), ("N", 0) };
            }
        }

        private static bool HasEnding(Form form)
        {
            return form != Form.NoEnding;
        }

        // --- the check

        /// <summary>
        /// With a key not used before: the other side starts nothing, an item type that no condition names starts
        /// nothing, and each condition starts one partition that every item type reaches.
        /// </summary>
        /// <param name="form">context form</param>
        /// <param name="active">event service of the side where the deployment is</param>
        /// <param name="other">event service of the other side</param>
        /// <param name="times">how often each output is expected</param>
        private void Check(
            Form form,
            EPEventService active,
            EPEventService other,
            int times = 1)
        {
            var key = "check" + ++_lastKey;
            var conditions = Conditions(form);
            var itemTypes = ItemTypes(form);

            foreach (var condition in conditions) {
                Expect(other, condition.Type, key, condition.P, 0);
            }

            if (itemTypes.Except(conditions.Select(_ => _.Type)).Any()) {
                Expect(active, "X", key, 0, 0);
            }

            foreach (var condition in conditions) {
                Expect(active, condition.Type, key, condition.P, 1, times);
                foreach (var type in itemTypes) {
                    var count = type == condition.Type ? 2 : 1;
                    Expect(active, type, key, type == "M" ? condition.P : 0, count, times);
                }

                if (HasEnding(form)) {
                    Expect(active, "B", key, 0, 0);
                }
            }
        }

        private void MoveNestedAndBack(
            Form form,
            bool partitionRunning,
            int times)
        {
            if (partitionRunning) {
                Expect(Runtime, "M", KEY, 1, 1, times);
            }

            MoveToStage();
            if (partitionRunning) {
                Expect(Staged, "M", KEY, 1, 2, times);
            }

            Check(form, Staged, Runtime, times);
            MoveToRuntime();
            Check(form, Runtime, Staged, times);

            Undeploy();
            Expect(Runtime, "M", KEY, 1, 0);
        }

        // --- support

        private EPEventService Runtime => _runtime.EventService;

        private EPEventService Staged => _stage.EventService;

        private void Deploy(Form form)
        {
            Deploy(form, "create context Ctx " + Declaration(form));
        }

        /// <summary>
        /// Deploys the context with one statement for each event type among its partition items.
        /// </summary>
        private void Deploy(
            Form form,
            string createContext)
        {
            var configuration = new Configuration();
            configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            configuration.Runtime.ExceptionHandling.AddClass(typeof(SupportKeyedStageExceptionHandlerFactory));
            configuration.Common.AddEventType("M", typeof(SupportKeyedStageM));
            configuration.Common.AddEventType("N", typeof(SupportKeyedStageN));
            configuration.Common.AddEventType("X", typeof(SupportKeyedStageX));
            configuration.Common.AddEventType("B", typeof(SupportKeyedStageB));
            configuration.Common.AddEventType("O", typeof(SupportKeyedStageO));
            configuration.Common.AddEventType("Q", typeof(SupportKeyedStageQ));

            var epl = createContext + ";\n" +
                      string.Concat(
                          ItemTypes(form)
                              .Select(
                                  type => "@name('s" + type + "') context Ctx " +
                                          "select Id as id, count(*) as c from " + type + ";\n"));

            _runtime = EPRuntimeProvider.GetRuntime("keyedstage-" + Guid.NewGuid(), configuration);
            var compiled = EPCompilerProvider.Compiler.Compile(epl, new CompilerArguments(configuration));
            var deployment = _runtime.DeploymentService.Deploy(compiled);
            _deploymentId = deployment.DeploymentId;

            foreach (var type in ItemTypes(form)) {
                _runtime.DeploymentService.GetStatement(_deploymentId, "s" + type).Events += (
                    sender,
                    args) => {
                    foreach (var row in args.NewEvents) {
                        _outputs.Add(Output(type, (int) row.Get("id"), (long) row.Get("c")));
                    }
                };
            }

            _stage = _runtime.StageService.GetStage("keyedstage");
        }

        private void MoveToStage()
        {
            _stage.Stage(new[] { _deploymentId });
            AssertNoException("the move to the stage");
        }

        private void MoveToRuntime()
        {
            _stage.Unstage(new[] { _deploymentId });
            AssertNoException("the move to the runtime");
        }

        private void Undeploy()
        {
            _runtime.DeploymentService.Undeploy(_deploymentId);
            AssertNoException("the undeploy");
        }

        private static string Output(
            string type,
            int id,
            long count)
        {
            return $"{type} event {id} with count {count}";
        }

        /// <summary>
        /// Sends one event and asserts what it outputs: nothing for a count of zero, and otherwise the event with
        /// that count, as often as given.
        /// </summary>
        private void Expect(
            EPEventService events,
            string type,
            string key,
            int p,
            long count,
            int times = 1)
        {
            var id = ++_lastId;
            var side = events == _runtime.EventService ? "runtime" : "stage";
            var what = $"event {id}: {type} with key {key} and P={p}, sent to the {side}";
            var before = _outputs.Count;

            events.SendEventBean(MakeEvent(type, key, id, p), type);

            var expected = count == 0
                ? Array.Empty<string>()
                : Enumerable.Repeat(Output(type, id, count), times).ToArray();
            AssertNoException(what);
            Assert.That(_outputs.Skip(before).ToArray(), Is.EqualTo(expected), "output of " + what);
        }

        private void AssertNoException(string what)
        {
            Assert.That(
                SupportKeyedStageExceptionHandlerFactory.Exceptions(_runtime.URI),
                Is.Empty,
                "exceptions handled by the runtime after " + what);
        }

        private static object MakeEvent(
            string type,
            string key,
            int id,
            int p)
        {
            switch (type) {
                case "M":
                    return new SupportKeyedStageM(key, id, p);

                case "N":
                    return new SupportKeyedStageN(key, id);

                case "X":
                    return new SupportKeyedStageX(key, id);

                case "B":
                    return new SupportKeyedStageB(key, id);

                case "O":
                    return new SupportKeyedStageO(id);

                case "Q":
                    return new SupportKeyedStageQ(id);

                default:
                    throw new ArgumentOutOfRangeException(nameof(type));
            }
        }
    }

    public class SupportKeyedStageM
    {
        public SupportKeyedStageM(
            string k,
            int id,
            int p)
        {
            K = k;
            Id = id;
            P = p;
        }

        public string K { get; }
        public int Id { get; }
        public int P { get; }
    }

    public class SupportKeyedStageN
    {
        public SupportKeyedStageN(
            string k,
            int id)
        {
            K = k;
            Id = id;
        }

        public string K { get; }
        public int Id { get; }
    }

    public class SupportKeyedStageX
    {
        public SupportKeyedStageX(
            string k,
            int id)
        {
            K = k;
            Id = id;
        }

        public string K { get; }
        public int Id { get; }
    }

    public class SupportKeyedStageB
    {
        public SupportKeyedStageB(
            string k,
            int id)
        {
            K = k;
            Id = id;
        }

        public string K { get; }
        public int Id { get; }
    }

    public class SupportKeyedStageO
    {
        public SupportKeyedStageO(int id)
        {
            Id = id;
        }

        public int Id { get; }
    }

    public class SupportKeyedStageQ
    {
        public SupportKeyedStageQ(int id)
        {
            Id = id;
        }

        public int Id { get; }
    }

    /// <summary>
    /// Keeps, by runtime URI, the exceptions that reach a runtime's exception handler.
    /// </summary>
    public class SupportKeyedStageExceptionHandlerFactory : ExceptionHandlerFactory
    {
        private static readonly ConcurrentDictionary<string, ConcurrentQueue<string>> Handled =
            new ConcurrentDictionary<string, ConcurrentQueue<string>>();

        public ExceptionHandler GetHandler(ExceptionHandlerFactoryContext context)
        {
            var exceptions = Handled.GetOrAdd(context.RuntimeURI, _ => new ConcurrentQueue<string>());
            return (
                sender,
                args) => exceptions.Enqueue(
                args.IsInboundPoolException
                    ? args.InboundPoolContext.ToString()
                    : args.Context.Exception.ToString());
        }

        public static string[] Exceptions(string runtimeUri)
        {
            return Handled.TryGetValue(runtimeUri, out var exceptions)
                ? exceptions.ToArray()
                : Array.Empty<string>();
        }

        public static void Remove(string runtimeUri)
        {
            Handled.TryRemove(runtimeUri, out _);
        }
    }
} // end of namespace
