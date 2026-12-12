using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

using NUnit.Framework;

namespace com.espertech.esper.compat.magic
{
    [TestFixture]
    public class MagicTypeTests
    {
        public enum CacheKind
        {
            Type,
            Accessor
        }

        public enum FirstLookup
        {
            Type,
            Accessor,
            DerivedAndBaseType
        }

        private const int THREADS = 16;
        private const int ROUNDS = 20;

        private class Holder<T>
        {
            public string GetText()
            {
                return "text";
            }
        }

        private class SampleBase
        {
            public int Inherited { get; set; }
        }

        private class Sample : SampleBase
        {
            public int Simple { get; set; }
            public int[] Indexed { get; set; }
            public Dictionary<string, string> Mapped { get; set; }
        }

        private struct SampleStruct
        {
            public int Width { get; set; }
        }

        private static MethodInfo NewMethod()
        {
            return typeof(Holder<>).MakeGenericType(CacheProbes.NewType()).GetMethod("GetText");
        }

        /// <summary>
        /// A key that nothing has looked up, for the cache under test.
        /// </summary>
        private static object NewKey(CacheKind cache)
        {
            return cache == CacheKind.Type ? CacheProbes.NewType() : (object) NewMethod();
        }

        private static object Lookup(CacheKind cache, object key)
        {
            return cache == CacheKind.Type
                ? MagicType.GetCachedType((Type) key)
                : (object) MagicType.GetLambdaAccessor((MethodInfo) key);
        }

        /// <summary>
        /// A probe key that runs one hook when the cache hashes it and another while its entry is built.
        /// </summary>
        private static object NewProbe(CacheKind cache, Action onHashCode, Action onBuild)
        {
            if (cache == CacheKind.Type) {
                return new ProbeType(CacheProbes.NewType()) {
                    OnHashCode = onHashCode,
                    OnBaseType = onBuild
                };
            }

            return new ProbeMethod {
                OnHashCode = onHashCode,
                OnDeclaringType = onBuild
            };
        }

        [TestCase(CacheKind.Type)]
        [TestCase(CacheKind.Accessor)]
        public void CachedLookupCompletesWhileAnotherLookupIsPaused(CacheKind cache)
        {
            var key = NewKey(cache);
            var cached = Lookup(cache, key);
            var pause = new Pause();
            var probe = NewProbe(cache, pause.Hit, null);

            var found = CacheProbes.WhilePaused(
                pause,
                () => Lookup(cache, probe),
                () => Lookup(cache, key));

            Assert.That(found, Is.SameAs(cached));
        }

        [TestCase(CacheKind.Type)]
        [TestCase(CacheKind.Accessor)]
        public void CachedLookupCompletesWhileAnotherEntryIsBeingBuilt(CacheKind cache)
        {
            var key = NewKey(cache);
            var cached = Lookup(cache, key);
            var pause = new Pause();
            var probe = NewProbe(cache, null, pause.Hit);

            var found = CacheProbes.WhilePaused(
                pause,
                () => Lookup(cache, probe),
                () => Lookup(cache, key));

            Assert.That(found, Is.SameAs(cached));
        }

        [TestCase(FirstLookup.Type)]
        [TestCase(FirstLookup.Accessor)]
        [TestCase(FirstLookup.DerivedAndBaseType)]
        public void ConcurrentFirstLookupsShareOneInstance(FirstLookup lookup)
        {
            for (var round = 0; round < ROUNDS; round++) {
                if (lookup == FirstLookup.DerivedAndBaseType) {
                    AssertDerivedAndBaseTypeAreShared();
                    continue;
                }

                var cache = lookup == FirstLookup.Type ? CacheKind.Type : CacheKind.Accessor;
                var key = NewKey(cache);

                var found = CacheProbes.Together(THREADS, _ => Lookup(cache, key));
                var later = Lookup(cache, key);

                Assert.That(later, Is.Not.Null);
                foreach (var instance in found) {
                    Assert.That(instance, Is.SameAs(later));
                }
            }
        }

        private static void AssertDerivedAndBaseTypeAreShared()
        {
            var baseType = CacheProbes.NewType();
            var derivedType = CacheProbes.NewType(baseType);

            var found = CacheProbes.Together(
                THREADS,
                index => MagicType.GetCachedType(index % 2 == 0 ? derivedType : baseType));

            var derived = MagicType.GetCachedType(derivedType);
            var parent = MagicType.GetCachedType(baseType);

            for (var index = 0; index < THREADS; index++) {
                Assert.That(found[index], Is.SameAs(index % 2 == 0 ? derived : parent));
            }

            Assert.That(derived.BaseType, Is.SameAs(parent));
        }

        [Test]
        public void EntryIsBuiltOnceWhenAnotherThreadAsksDuringTheBuild()
        {
            // what one undisturbed build reads
            var readsPerBuild = 0;
            var reference = new ProbeType(CacheProbes.NewType()) {
                OnBaseType = () => Interlocked.Increment(ref readsPerBuild)
            };
            MagicType.GetCachedType(reference);
            Assert.That(readsPerBuild, Is.GreaterThan(0));

            var reads = 0;
            var pause = new Pause();
            var probe = new ProbeType(CacheProbes.NewType()) {
                OnBaseType = () => {
                    Interlocked.Increment(ref reads);
                    pause.Hit();
                }
            };

            var first = new Worker<MagicType>(() => MagicType.GetCachedType(probe));
            Worker<MagicType> second;
            try {
                pause.WaitUntilReached();

                var asking = new ManualResetEventSlim();
                second = new Worker<MagicType>(
                    () => {
                        asking.Set();
                        return MagicType.GetCachedType(probe);
                    });

                Assert.That(asking.Wait(CacheProbes.Limit), Is.True, "the second thread did not start");
                // lets the second thread get as far as it can before the first is released
                SpinWait.SpinUntil(() => second.IsBlockedOrFinished, CacheProbes.Limit);
            }
            finally {
                pause.Release();
            }

            Assert.That(second.Result, Is.SameAs(first.Result));
            Assert.That(reads, Is.EqualTo(readsPerBuild));
        }

        [Test]
        public void ResolvedPropertiesAndAccessorsAreUnchanged()
        {
            var sample = new Sample {
                Simple = 1,
                Indexed = new[] { 2, 3 },
                Mapped = new Dictionary<string, string> { { "k", "v" } },
                Inherited = 4
            };
            var sampleStruct = new SampleStruct { Width = 5 };

            for (var lookup = 0; lookup < 2; lookup++) {
                var type = MagicType.GetCachedType(typeof(Sample));
                var structType = MagicType.GetCachedType(typeof(SampleStruct));

                AssertProperty(type, "Simple", sample, sample.Simple, false, false);
                AssertProperty(type, "Indexed", sample, sample.Indexed, true, false);
                AssertProperty(type, "Mapped", sample, sample.Mapped, false, true);
                AssertProperty(type, "Inherited", sample, sample.Inherited, false, false);
                AssertProperty(structType, "Width", sampleStruct, sampleStruct.Width, false, false);
            }
        }

        private static void AssertProperty(
            MagicType type,
            string name,
            object instance,
            object expected,
            bool indexed,
            bool mapped)
        {
            var property = type.ResolveProperty(name, PropertyResolutionStyle.CASE_SENSITIVE);

            Assert.That(property, Is.Not.Null, name);
            Assert.That(property.Name, Is.EqualTo(name));
            Assert.That(property.EventPropertyType.HasFlag(PropertyType.SIMPLE), Is.True, name);
            Assert.That(property.EventPropertyType.HasFlag(PropertyType.INDEXED), Is.EqualTo(indexed), name);
            Assert.That(property.EventPropertyType.HasFlag(PropertyType.MAPPED), Is.EqualTo(mapped), name);

            var accessor = MagicType.GetLambdaAccessor(property.GetMethod);
            Assert.That(accessor.Invoke(instance), Is.EqualTo(expected), name);
        }

        [TestCase(CacheKind.Type)]
        [TestCase(CacheKind.Accessor)]
        public void FailedBuildIsTriedAgain(CacheKind cache)
        {
            var attempts = 0;
            var probe = NewProbe(
                cache,
                null,
                () => {
                    attempts++;
                    throw new ProbeException();
                });

            Assert.Throws<ProbeException>(() => Lookup(cache, probe));
            var attemptsAfterFirst = attempts;
            Assert.That(attemptsAfterFirst, Is.GreaterThan(0));

            Assert.Throws<ProbeException>(() => Lookup(cache, probe));
            Assert.That(attempts, Is.GreaterThan(attemptsAfterFirst));

            // on another thread, so that anything the failure left held shows
            var other = new Worker<object>(() => Lookup(cache, NewKey(cache)));
            Assert.That(other.Result, Is.Not.Null);
        }
    }
}
