using System;
using System.Collections;
using System.Collections.Generic;

using NUnit.Framework;

namespace com.espertech.esper.compat.magic
{
    [TestFixture]
    public class MagicMarkerTests
    {
        public enum FactoryKind
        {
            Collection,
            List,
            Dictionary,
            StringDictionary
        }

        private const int THREADS = 16;
        private const int ROUNDS = 20;

        private static MagicMarker NewMarker()
        {
            return new MagicMarker(new DefaultGenericTypeCasterFactory());
        }

        /// <summary>
        /// A value of a type the factory supports.
        /// </summary>
        private static object Sample(FactoryKind kind)
        {
            switch (kind) {
                case FactoryKind.Collection:
                    return new HashSet<string> { "a", "b" };
                case FactoryKind.List:
                    return new List<int> { 3, 1, 2 };
                case FactoryKind.Dictionary:
                    return new Dictionary<int, string> { { 1, "one" }, { 2, "two" } };
                default:
                    return new Dictionary<string, int> { { "one", 1 }, { "two", 2 } };
            }
        }

        private static Delegate Lookup(MagicMarker marker, FactoryKind kind, Type type)
        {
            switch (kind) {
                case FactoryKind.Collection:
                    return marker.GetCollectionFactory(type);
                case FactoryKind.List:
                    return marker.GetListFactory(type);
                case FactoryKind.Dictionary:
                    return marker.GetDictionaryFactory(type);
                default:
                    return marker.GetStringDictionaryFactory(type);
            }
        }

        private static List<object> Items(IEnumerable source)
        {
            var items = new List<object>();
            foreach (var item in source) {
                items.Add(item);
            }

            return items;
        }

        private static List<(object, object)> Entries(IDictionary source)
        {
            var entries = new List<(object, object)>();
            foreach (DictionaryEntry entry in source) {
                entries.Add((entry.Key, entry.Value));
            }

            return entries;
        }

        private static List<(object, object)> Entries<TK>(IEnumerable<KeyValuePair<TK, object>> source)
        {
            var entries = new List<(object, object)>();
            foreach (var entry in source) {
                entries.Add((entry.Key, entry.Value));
            }

            return entries;
        }

        private static List<object> Wrapped(IEnumerable<object> wrapper)
        {
            var items = new List<object>();
            foreach (var item in wrapper) {
                items.Add(item);
            }

            return items;
        }

        /// <summary>
        /// Invokes the factory and checks that the wrapper holds what the value holds.
        /// </summary>
        private static void AssertWraps(Delegate factory, object value)
        {
            Assert.That(factory, Is.Not.Null);
            switch (factory) {
                case Func<object, IDictionary<string, object>> stringDictionary:
                    Assert.That(
                        Entries(stringDictionary.Invoke(value)),
                        Is.EquivalentTo(Entries((IDictionary) value)));
                    break;
                case Func<object, IDictionary<object, object>> dictionary:
                    Assert.That(
                        Entries(dictionary.Invoke(value)),
                        Is.EquivalentTo(Entries((IDictionary) value)));
                    break;
                // before the collection: a list factory also satisfies the collection factory's type
                case Func<object, IList<object>> list:
                    Assert.That(
                        Wrapped(list.Invoke(value)),
                        Is.EqualTo(Items((IEnumerable) value)));
                    break;
                case Func<object, ICollection<object>> collection:
                    Assert.That(
                        Wrapped(collection.Invoke(value)),
                        Is.EquivalentTo(Items((IEnumerable) value)));
                    break;
                default:
                    Assert.Fail("unexpected factory type");
                    break;
            }
        }

        [TestCase(FactoryKind.Collection)]
        [TestCase(FactoryKind.List)]
        [TestCase(FactoryKind.Dictionary)]
        [TestCase(FactoryKind.StringDictionary)]
        public void CachedLookupCompletesWhileAnotherLookupIsPaused(FactoryKind kind)
        {
            var marker = NewMarker();
            var value = Sample(kind);
            var cached = Lookup(marker, kind, value.GetType());
            var pause = new Pause();
            var probe = new ProbeType(CacheProbes.NewType()) { OnHashCode = pause.Hit };

            var found = CacheProbes.WhilePaused(
                pause,
                () => Lookup(marker, kind, probe),
                () => {
                    var factory = Lookup(marker, kind, value.GetType());
                    AssertWraps(factory, value);
                    return factory;
                });

            Assert.That(found, Is.SameAs(cached));
        }

        [TestCase(FactoryKind.Collection)]
        [TestCase(FactoryKind.List)]
        [TestCase(FactoryKind.Dictionary)]
        [TestCase(FactoryKind.StringDictionary)]
        public void CachedLookupCompletesWhileAnotherEntryIsBeingBuilt(FactoryKind kind)
        {
            var marker = NewMarker();
            var value = Sample(kind);
            var cached = Lookup(marker, kind, value.GetType());
            var pause = new Pause();
            var probe = new ProbeType(CacheProbes.NewType()) { OnGetInterfaces = pause.Hit };

            var found = CacheProbes.WhilePaused(
                pause,
                () => Lookup(marker, kind, probe),
                () => {
                    var factory = Lookup(marker, kind, value.GetType());
                    AssertWraps(factory, value);
                    return factory;
                });

            Assert.That(found, Is.SameAs(cached));
        }

        [TestCase(FactoryKind.Collection)]
        [TestCase(FactoryKind.List)]
        [TestCase(FactoryKind.Dictionary)]
        [TestCase(FactoryKind.StringDictionary)]
        public void ConcurrentFirstLookupsShareOneFactory(FactoryKind kind)
        {
            var type = Sample(kind).GetType();

            for (var round = 0; round < ROUNDS; round++) {
                var marker = NewMarker();

                var found = CacheProbes.Together(THREADS, _ => Lookup(marker, kind, type));
                var later = Lookup(marker, kind, type);

                Assert.That(later, Is.Not.Null);
                foreach (var factory in found) {
                    Assert.That(factory, Is.SameAs(later));
                }
            }
        }

        [Test]
        public void FactoriesKeepTheirResults()
        {
            var marker = NewMarker();
            var list = new List<int> { 3, 1, 2 };
            var set = new HashSet<string> { "a", "b" };
            var intKeyed = new Dictionary<int, string> { { 1, "one" }, { 2, "two" } };
            var stringKeyed = new Dictionary<string, int> { { "one", 1 }, { "two", 2 } };
            var text = "text";

            for (var lookup = 0; lookup < 2; lookup++) {
                AssertWraps(marker.GetCollectionFactory(list.GetType()), list);
                AssertWraps(marker.GetListFactory(list.GetType()), list);

                AssertWraps(marker.GetCollectionFactory(set.GetType()), set);

                AssertWraps(marker.GetDictionaryFactory(intKeyed.GetType()), intKeyed);
                AssertWraps(marker.GetCollectionFactory(intKeyed.GetType()), intKeyed);

                AssertWraps(marker.GetDictionaryFactory(stringKeyed.GetType()), stringKeyed);
                AssertWraps(marker.GetStringDictionaryFactory(stringKeyed.GetType()), stringKeyed);
                AssertWraps(marker.GetCollectionFactory(stringKeyed.GetType()), stringKeyed);

                Assert.That(marker.GetStringDictionaryFactory(intKeyed.GetType()), Is.Null);
                Assert.That(marker.GetStringDictionaryFactory(text.GetType()), Is.Null);
            }
        }

        [TestCase(FactoryKind.Collection, typeof(string))]
        [TestCase(FactoryKind.List, typeof(int))]
        [TestCase(FactoryKind.Dictionary, typeof(int))]
        public void CachedFactoryUsesReplacedTypeCasterFactory(FactoryKind kind, Type casterType)
        {
            var marker = NewMarker();
            var value = Sample(kind);
            var cached = Lookup(marker, kind, value.GetType());
            AssertWraps(cached, value);

            var recording = new RecordingTypeCasterFactory();
            marker.TypeCasterFactory = recording;
            AssertWraps(cached, value);

            Assert.That(recording.Requested, Does.Contain(casterType));
        }

        [TestCase(FactoryKind.Collection)]
        [TestCase(FactoryKind.List)]
        [TestCase(FactoryKind.Dictionary)]
        [TestCase(FactoryKind.StringDictionary)]
        public void FailedBuildIsTriedAgain(FactoryKind kind)
        {
            var marker = NewMarker();
            var value = Sample(kind);
            var attempts = 0;
            // stands for the value's own type, and fails the first time its interfaces are read
            var probe = new ProbeType(value.GetType()) {
                OnGetInterfaces = () => {
                    if (++attempts == 1) {
                        throw new ProbeException();
                    }
                }
            };

            Assert.Throws<ProbeException>(() => Lookup(marker, kind, probe));

            // on another thread, so that anything the failure left held shows
            var second = new Worker<Delegate>(() => Lookup(marker, kind, probe));
            AssertWraps(second.Result, value);
        }

        private class RecordingTypeCasterFactory : GenericTypeCasterFactory
        {
            public List<Type> Requested { get; } = new List<Type>();

            public GenericTypeCaster<T> Get<T>()
            {
                Requested.Add(typeof(T));
                return value => (T) value;
            }
        }
    }
}
