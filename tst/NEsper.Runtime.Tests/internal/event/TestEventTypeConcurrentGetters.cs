///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Xml;

using Avro;
using Avro.Generic;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.client.configuration.common;
using com.espertech.esper.common.client.util;
using com.espertech.esper.compiler.client;
using com.espertech.esper.runtime.client;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.@event
{
    public class SupportConcurrentGetterEventOne
    {
        public IDictionary<string, string> Mapped { get; set; }
        public string OnlyA { get; set; }
    }

    public class SupportConcurrentGetterEventTwo
    {
        public IDictionary<string, string> Mapped { get; set; }
    }

    /// <summary>
    /// Many threads look up and read the properties of events of one event type at the same time.
    /// </summary>
    [TestFixture]
    public class TestEventTypeConcurrentGetters : AbstractRuntimeTest
    {
        private const int THREADS = 8;
        private const int ROUNDS = 20;
        private const int EXPRESSIONS = 2000;
        private const int NESTED_RECORDS = 500;
        private const int DECLARED_PROPERTIES = 300;
        private const int XML_COMPARE_STRIDE = 100;
        private const int TIMEOUT_MILLIS = 60000;

        public enum AvroShape
        {
            MapEntries,
            ArrayRecordFields,
            NestedRecords
        }

        public enum VariantShape
        {
            NamedTypes,
            AnyType
        }

        /// <summary>One property expression and the check of the value that a thread reads for it.</summary>
        private class Property
        {
            public Property(
                string expression,
                Func<int, object, bool> isExpected)
            {
                Expression = expression;
                IsExpected = isExpected;
            }

            public string Expression { get; }

            /// <summary>Given the thread number and the value read.</summary>
            public Func<int, object, bool> IsExpected { get; }
        }

        [Test]
        public void WrapperEventPropertiesAreReadByManyThreads()
        {
            var configuration = NewConfiguration();
            configuration.Common.AddEventType("EventOne", typeof(SupportConcurrentGetterEventOne));

            var properties = new List<Property>();
            var index = 0;
            foreach (var entry in MappedProperties()) {
                properties.Add(entry);
                if (++index % 10 == 0) {
                    properties.Add(new Property("extra", (_, value) => Equals(value, "x")));
                }
            }

            Action<EPRuntime, int> send = (runtime, _) => runtime.EventService.SendEventBean(
                new SupportConcurrentGetterEventOne { Mapped = NewMap() },
                "EventOne");

            AssertConcurrentReads(
                configuration,
                "@name('plain') select * from EventOne;\n" +
                "@name('s0') select *, 'x' as extra from EventOne;\n",
                (runtime, deployment) => {
                    var plain = Listen(deployment, "plain");
                    var wrapped = Listen(deployment, "s0");
                    send(runtime, 0);
                    ReadAll(plain[0], MappedExpressions());
                    Assert.That(wrapped[0].Get("extra"), Is.EqualTo("x"));
                },
                send,
                properties);
        }

        [Test]
        public void SchemaXmlEventPropertiesAreReadByManyThreads()
        {
            const string schema =
                "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\">" +
                "<xs:element name=\"root\"><xs:complexType><xs:sequence>" +
                "<xs:element name=\"nested\"><xs:complexType><xs:sequence>" +
                "<xs:element name=\"item\" type=\"xs:int\" maxOccurs=\"unbounded\"/>" +
                "</xs:sequence></xs:complexType></xs:element>" +
                "</xs:sequence></xs:complexType></xs:element>" +
                "</xs:schema>";

            AssertConcurrentXmlReads(schema, i => i);
        }

        [Test]
        public void SchemalessXmlEventPropertiesAreReadByManyThreads()
        {
            AssertConcurrentXmlReads(null, i => i.ToString());
        }

        [TestCase(AvroShape.MapEntries)]
        [TestCase(AvroShape.ArrayRecordFields)]
        [TestCase(AvroShape.NestedRecords)]
        public void AvroEventPropertiesAreReadByManyThreads(AvroShape shape)
        {
            // the Avro assembly must be loaded before the configuration is used
            Assert.That(typeof(global::NEsper.Avro.Core.AvroEventType).Assembly, Is.Not.Null);

            var schema = NewAvroSchema();
            var configuration = NewConfiguration();
            configuration.Common.EventMeta.AvroSettings.IsEnableAvro = true;
            configuration.Common.AddEventTypeAvro("AvroEvent", new ConfigurationCommonEventTypeAvro(schema));

            IList<Property> properties;
            switch (shape) {
                case AvroShape.MapEntries:
                    properties = Enumerable.Range(0, EXPRESSIONS)
                        .Select(i => new Property($"m('k{i}')", (_, value) => Equals(value, "v" + i)))
                        .ToList();
                    break;

                case AvroShape.ArrayRecordFields:
                    properties = Enumerable.Range(0, EXPRESSIONS)
                        .Select(i => new Property($"recs[{i}].v", (_, value) => Equals(value, i)))
                        .ToList();
                    break;

                default:
                    properties = Enumerable.Range(0, NESTED_RECORDS)
                        .Select(
                            i => new Property(
                                $"holder.r{i}",
                                (_, value) => value is GenericRecord record &&
                                              record.TryGetValue("v", out var field) &&
                                              Equals(field, i)))
                        .ToList();
                    break;
            }

            AssertConcurrentReads(
                configuration,
                "@name('s0') select * from AvroEvent;\n",
                null,
                (runtime, _) => runtime.EventService.SendEventAvro(NewAvroRecord(schema), "AvroEvent"),
                properties);
        }

        [TestCase(VariantShape.NamedTypes)]
        [TestCase(VariantShape.AnyType)]
        public void VariantStreamEventPropertiesAreReadByManyThreads(VariantShape shape)
        {
            var configuration = NewConfiguration();
            configuration.Common.AddEventType("EventOne", typeof(SupportConcurrentGetterEventOne));
            configuration.Common.AddEventType("EventTwo", typeof(SupportConcurrentGetterEventTwo));

            var variant = new ConfigurationCommonVariantStream();
            if (shape == VariantShape.AnyType) {
                variant.TypeVariance = TypeVariance.ANY;
            }
            else {
                variant.AddEventTypeName("EventOne");
                variant.AddEventTypeName("EventTwo");
            }

            configuration.Common.AddVariantStream("VariantEvents", variant);

            var properties = new List<Property>();
            var index = 0;
            foreach (var entry in MappedProperties()) {
                properties.Add(entry);
                if (++index % 10 == 0 && shape == VariantShape.AnyType) {
                    // threads with an even number read events of the first type
                    properties.Add(
                        new Property(
                            "OnlyA",
                            (thread, value) => thread % 2 == 0 ? Equals(value, "a") : value == null));
                }
            }

            Action<EPRuntime, int> send = (runtime, thread) => {
                if (thread % 2 == 0) {
                    runtime.EventService.SendEventBean(
                        new SupportConcurrentGetterEventOne { Mapped = NewMap(), OnlyA = "a" },
                        "EventOne");
                }
                else {
                    runtime.EventService.SendEventBean(
                        new SupportConcurrentGetterEventTwo { Mapped = NewMap() },
                        "EventTwo");
                }
            };

            AssertConcurrentReads(
                configuration,
                "insert into VariantEvents select * from EventOne;\n" +
                "insert into VariantEvents select * from EventTwo;\n" +
                "@name('plainOne') select * from EventOne;\n" +
                "@name('plainTwo') select * from EventTwo;\n" +
                "@name('s0') select * from VariantEvents;\n",
                (runtime, deployment) => {
                    var plainOne = Listen(deployment, "plainOne");
                    var plainTwo = Listen(deployment, "plainTwo");
                    send(runtime, 0);
                    send(runtime, 1);
                    ReadAll(plainOne[0], MappedExpressions().Append("OnlyA"));
                    ReadAll(plainTwo[0], MappedExpressions());
                },
                send,
                properties);
        }

        /// <summary>
        /// Properties that both member types declare are read through a variant stream without having been read
        /// before from an event of a member type.
        /// </summary>
        [TestCase(VariantShape.NamedTypes)]
        [TestCase(VariantShape.AnyType)]
        public void DeclaredVariantPropertiesAreFirstReadByManyThreads(VariantShape shape)
        {
            var names = Enumerable.Range(0, DECLARED_PROPERTIES).Select(i => "p" + i).ToArray();
            var declared = names.ToDictionary(name => name, _ => (object) typeof(string));
            var data = names.ToDictionary(name => name, name => (object) ("v" + name));

            var configuration = NewConfiguration();
            configuration.Common.AddEventType("MapOne", declared);
            configuration.Common.AddEventType("MapTwo", new Dictionary<string, object>(declared));

            var variant = new ConfigurationCommonVariantStream();
            if (shape == VariantShape.AnyType) {
                variant.TypeVariance = TypeVariance.ANY;
            }
            else {
                variant.AddEventTypeName("MapOne");
                variant.AddEventTypeName("MapTwo");
            }

            configuration.Common.AddVariantStream("VariantEvents", variant);

            // named types: a statement selects the properties; any type: getters are looked up and then read
            var selection = shape == VariantShape.NamedTypes ? string.Join(",", names) : "*";
            var compiled = Compile(
                configuration,
                "insert into VariantEvents select * from MapOne;\n" +
                "insert into VariantEvents select * from MapTwo;\n" +
                "@name('s0') select " + selection + " from VariantEvents;\n");

            Action<EPRuntime, int> send = (runtime, thread) =>
                runtime.EventService.SendEventMap(data, thread % 2 == 0 ? "MapOne" : "MapTwo");

            AssertRounds(
                configuration,
                compiled,
                (runtime, deployment) => {
                    var received = Listen(deployment, "s0");

                    if (shape == VariantShape.NamedTypes) {
                        var result = RunThreads(thread => send(runtime, thread));
                        if (result.Failure == null && !result.TimedOut) {
                            Assert.That(received.Count, Is.EqualTo(THREADS));
                            foreach (var theEvent in received) {
                                foreach (var name in names) {
                                    Assert.That(theEvent.Get(name), Is.EqualTo("v" + name));
                                }
                            }
                        }

                        return result;
                    }

                    for (var thread = 0; thread < THREADS; thread++) {
                        send(runtime, thread);
                    }

                    Assert.That(received.Count, Is.EqualTo(THREADS));
                    var events = received.ToArray();
                    var getters = names.Select(name => events[0].EventType.GetGetter(name)).ToArray();
                    Assert.That(getters, Has.None.Null);

                    return RunThreads(
                        thread => {
                            for (var i = 0; i < names.Length; i++) {
                                var value = getters[i].Get(events[thread]);
                                if (!Equals(value, "v" + names[i])) {
                                    throw new InvalidOperationException($"wrong value for {names[i]}: {value}");
                                }
                            }
                        });
                });
        }

        /// <summary>
        /// Two XML types whose root elements have the same name, but whose schemas differ, each keep their own
        /// properties when their events are read through a variant stream. Uses one thread.
        /// </summary>
        [TestCase("XmlOne", "XmlTwo")]
        [TestCase("XmlTwo", "XmlOne")]
        public void VariantStreamReadsXmlTypesWithTheSameRootElement(
            string firstTypeName,
            string secondTypeName)
        {
            var configuration = NewConfiguration();
            configuration.Common.EventMeta.IsEnableXmlXsd = true;
            AddXmlTypeWithIntElement(configuration, "XmlOne", "a");
            AddXmlTypeWithIntElement(configuration, "XmlTwo", "b");

            var variant = new ConfigurationCommonVariantStream { TypeVariance = TypeVariance.ANY };
            configuration.Common.AddVariantStream("VariantEvents", variant);

            var compiled = Compile(
                configuration,
                "insert into VariantEvents select * from XmlOne;\n" +
                "insert into VariantEvents select * from XmlTwo;\n" +
                "@name('s0') select a, b from VariantEvents;\n");

            var runtime = EPRuntimeProvider.GetRuntime(TestContext.CurrentContext.Test.ID, configuration);
            try {
                var received = Listen(runtime.DeploymentService.Deploy(compiled), "s0");

                foreach (var typeName in new[] { firstTypeName, secondTypeName, firstTypeName, secondTypeName }) {
                    var element = typeName == "XmlOne" ? "a" : "b";
                    var xml = new XmlDocument();
                    xml.LoadXml($"<root><{element}>5</{element}></root>");

                    received.Clear();
                    runtime.EventService.SendEventXMLDOM(xml, typeName);

                    // one send can deliver more than one result; each of them must have the sent values
                    Assert.That(received, Is.Not.Empty);
                    foreach (var theEvent in received) {
                        Assert.That(
                            theEvent.Get("a"),
                            Is.EqualTo(typeName == "XmlOne" ? (object) 5 : null),
                            $"property a of a {typeName} event");
                        Assert.That(
                            theEvent.Get("b"),
                            Is.EqualTo(typeName == "XmlTwo" ? (object) 5 : null),
                            $"property b of a {typeName} event");
                    }
                }
            }
            finally {
                runtime.Destroy();
            }
        }

        private static void AddXmlTypeWithIntElement(
            Configuration configuration,
            string typeName,
            string element)
        {
            var schema =
                "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\">" +
                "<xs:element name=\"root\"><xs:complexType><xs:sequence>" +
                $"<xs:element name=\"{element}\" type=\"xs:int\"/>" +
                "</xs:sequence></xs:complexType></xs:element>" +
                "</xs:schema>";

            configuration.Common.AddEventType(
                typeName,
                new ConfigurationCommonEventTypeXMLDOM { RootElementName = "root", SchemaText = schema });
        }

        private void AssertConcurrentXmlReads(
            string schemaText,
            Func<int, object> expected)
        {
            var configuration = NewConfiguration();
            configuration.Common.EventMeta.IsEnableXmlXsd = true;

            var xmlType = new ConfigurationCommonEventTypeXMLDOM { RootElementName = "root" };
            if (schemaText != null) {
                xmlType.SchemaText = schemaText;
            }

            configuration.Common.AddEventType("XmlEvent", xmlType);

            var document = "<root><nested>" +
                           string.Concat(Enumerable.Range(0, EXPRESSIONS).Select(i => $"<item>{i}</item>")) +
                           "</nested></root>";

            var properties = Enumerable.Range(0, EXPRESSIONS)
                .Select(i => new Property($"nested.item[{i}]", (_, value) => Equals(value, expected(i))))
                .ToList();

            AssertConcurrentReads(
                configuration,
                "@name('s0') select * from XmlEvent;\n",
                null,
                (runtime, _) => {
                    var xml = new XmlDocument();
                    xml.LoadXml(document);
                    runtime.EventService.SendEventXMLDOM(xml, "XmlEvent");
                },
                properties,
                XML_COMPARE_STRIDE);
        }

        /// <summary>
        /// In each round every thread looks up all the getters through the type of its own event, then reads that
        /// event through them.
        /// </summary>
        private void AssertConcurrentReads(
            Configuration configuration,
            string epl,
            Action<EPRuntime, EPDeployment> readFirst,
            Action<EPRuntime, int> send,
            IList<Property> properties,
            int compareStride = 1)
        {
            AssertRounds(
                configuration,
                Compile(configuration, epl),
                (runtime, deployment) => {
                    readFirst?.Invoke(runtime, deployment);

                    var received = Listen(deployment, "s0");
                    for (var thread = 0; thread < THREADS; thread++) {
                        send(runtime, thread);
                    }

                    Assert.That(received.Count, Is.EqualTo(THREADS));
                    var events = received.ToArray();

                    return RunThreads(
                        thread => {
                            var theEvent = events[thread];
                            var getters = new EventPropertyGetter[properties.Count];
                            for (var i = 0; i < getters.Length; i++) {
                                getters[i] = theEvent.EventType.GetGetter(properties[i].Expression);
                                if (getters[i] == null) {
                                    throw new InvalidOperationException(
                                        "no getter for " + properties[i].Expression);
                                }
                            }

                            // when only every n-th value is compared, the threads compare different values
                            var start = thread * compareStride / THREADS;
                            for (var i = start; i < getters.Length; i += compareStride) {
                                var value = getters[i].Get(theEvent);
                                if (!properties[i].IsExpected(thread, value)) {
                                    throw new InvalidOperationException(
                                        $"wrong value for {properties[i].Expression}: {value ?? "null"}");
                                }
                            }
                        });
                });
        }

        /// <summary>Runs each round in a new runtime, and so with new event types.</summary>
        private void AssertRounds(
            Configuration configuration,
            EPCompiled compiled,
            Func<EPRuntime, EPDeployment, (Exception Failure, bool TimedOut)> round)
        {
            var failedRounds = 0;
            var timedOutRounds = 0;
            Exception firstFailure = null;

            for (var i = 0; i < ROUNDS; i++) {
                var runtime = EPRuntimeProvider.GetRuntime(
                    $"{TestContext.CurrentContext.Test.ID}-{i}",
                    configuration);
                try {
                    var result = round(runtime, runtime.DeploymentService.Deploy(compiled));
                    if (result.Failure != null) {
                        failedRounds++;
                        firstFailure ??= result.Failure;
                    }

                    if (result.TimedOut) {
                        timedOutRounds++;
                    }
                }
                finally {
                    runtime.Destroy();
                }
            }

            if (failedRounds > 0 || timedOutRounds > 0) {
                Assert.Fail(
                    $"Of {ROUNDS} rounds, {failedRounds} had an exception or a wrong value " +
                    $"and {timedOutRounds} had a thread that timed out.\n" +
                    $"First exception: {firstFailure?.ToString() ?? "(none)"}");
            }
        }

        /// <summary>Releases the threads together and waits for them.</summary>
        private static (Exception Failure, bool TimedOut) RunThreads(Action<int> body)
        {
            var failures = new List<Exception>();
            var gate = new Barrier(THREADS);
            var threads = Enumerable.Range(0, THREADS)
                .Select(
                    number => new Thread(
                        () => {
                            gate.SignalAndWait();
                            try {
                                body(number);
                            }
                            catch (Exception e) {
                                lock (failures) {
                                    failures.Add(e);
                                }
                            }
                        }) { IsBackground = true })
                .ToArray();

            var clock = Stopwatch.StartNew();
            foreach (var thread in threads) {
                thread.Start();
            }

            var timedOut = false;
            foreach (var thread in threads) {
                var remaining = (int) Math.Max(0, TIMEOUT_MILLIS - clock.ElapsedMilliseconds);
                timedOut |= !thread.Join(remaining);
            }

            lock (failures) {
                return (failures.FirstOrDefault(), timedOut);
            }
        }

        private Configuration NewConfiguration()
        {
            var configuration = new Configuration(Container);
            configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            return configuration;
        }

        private static EPCompiled Compile(
            Configuration configuration,
            string epl)
        {
            return EPCompilerProvider.Compiler.Compile(epl, new CompilerArguments(configuration));
        }

        private static List<EventBean> Listen(
            EPDeployment deployment,
            string statementName)
        {
            var received = new List<EventBean>();
            deployment.Statements.First(statement => statement.Name == statementName).Events +=
                (_, args) => {
                    lock (received) {
                        received.AddRange(args.NewEvents);
                    }
                };
            return received;
        }

        private static void ReadAll(
            EventBean theEvent,
            IEnumerable<string> expressions)
        {
            foreach (var expression in expressions) {
                Assert.That(theEvent.Get(expression), Is.Not.Null);
            }
        }

        private static IEnumerable<string> MappedExpressions()
        {
            return Enumerable.Range(0, EXPRESSIONS).Select(i => $"Mapped('k{i}')");
        }

        private static IEnumerable<Property> MappedProperties()
        {
            return Enumerable.Range(0, EXPRESSIONS)
                .Select(i => new Property($"Mapped('k{i}')", (_, value) => Equals(value, "v" + i)));
        }

        private static IDictionary<string, string> NewMap()
        {
            return Enumerable.Range(0, EXPRESSIONS).ToDictionary(i => "k" + i, i => "v" + i);
        }

        private static RecordSchema NewAvroSchema()
        {
            var nested = string.Join(
                ",",
                Enumerable.Range(0, NESTED_RECORDS)
                    .Select(
                        i => $"{{\"name\":\"r{i}\",\"type\":{{\"type\":\"record\",\"name\":\"R{i}\"," +
                             "\"fields\":[{\"name\":\"v\",\"type\":\"int\"}]}}"));

            return (RecordSchema) Schema.Parse(
                "{\"type\":\"record\",\"name\":\"Top\",\"fields\":[" +
                "{\"name\":\"m\",\"type\":{\"type\":\"map\",\"values\":\"string\"}}," +
                "{\"name\":\"recs\",\"type\":{\"type\":\"array\",\"items\":" +
                "{\"type\":\"record\",\"name\":\"Item\",\"fields\":[{\"name\":\"v\",\"type\":\"int\"}]}}}," +
                "{\"name\":\"holder\",\"type\":{\"type\":\"record\",\"name\":\"Holder\",\"fields\":[" +
                nested +
                "]}}]}");
        }

        private static GenericRecord NewAvroRecord(RecordSchema schema)
        {
            var itemSchema = (RecordSchema) ((ArraySchema) schema["recs"].Schema).ItemSchema;
            var holderSchema = (RecordSchema) schema["holder"].Schema;

            var items = Enumerable.Range(0, EXPRESSIONS)
                .Select(
                    i => {
                        var item = new GenericRecord(itemSchema);
                        item.Add("v", i);
                        return (object) item;
                    })
                .ToArray();

            var holder = new GenericRecord(holderSchema);
            for (var i = 0; i < NESTED_RECORDS; i++) {
                var inner = new GenericRecord((RecordSchema) holderSchema["r" + i].Schema);
                inner.Add("v", i);
                holder.Add("r" + i, inner);
            }

            var record = new GenericRecord(schema);
            record.Add("m", Enumerable.Range(0, EXPRESSIONS).ToDictionary(i => "k" + i, i => (object) ("v" + i)));
            record.Add("recs", items);
            record.Add("holder", holder);
            return record;
        }
    }
}
