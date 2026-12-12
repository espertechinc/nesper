using System;
using System.Collections.Generic;
using System.Threading;

using com.espertech.esper.compat.magic;

using NUnit.Framework;

namespace com.espertech.esper.compat.collections
{
    [TestFixture]
    public class GenericExtensionsTests
    {
        public enum PausePoint
        {
            LookingUp,
            WorkingOutANewAnswer
        }

        private const int THREADS = 16;
        private const int TYPES_PER_THREAD = 250;

        private static Type StringKeyed()
        {
            return typeof(Dictionary<,>).MakeGenericType(typeof(string), CacheProbes.NewType());
        }

        private static Type IntKeyed()
        {
            return typeof(Dictionary<,>).MakeGenericType(typeof(int), CacheProbes.NewType());
        }

        [Test]
        public void ConcurrentFirstSightsGiveTheRightAnswer()
        {
            var types = new Type[THREADS][];
            for (var thread = 0; thread < THREADS; thread++) {
                types[thread] = new Type[TYPES_PER_THREAD];
                for (var index = 0; index < TYPES_PER_THREAD; index++) {
                    types[thread][index] = index % 2 == 0 ? StringKeyed() : IntKeyed();
                    // loads the interfaces now, so that the threads spend their time on the cache
                    types[thread][index].GetInterfaces();
                }
            }

            var errors = new List<Exception>();
            var wrong = 0;

            void Ask(Type[] asked)
            {
                for (var index = 0; index < asked.Length; index++) {
                    try {
                        if (asked[index].IsGenericStringDictionary() != (index % 2 == 0)) {
                            Interlocked.Increment(ref wrong);
                        }
                    }
                    catch (Exception e) {
                        lock (errors) {
                            errors.Add(e);
                        }
                    }
                }
            }

            CacheProbes.Together(
                THREADS,
                thread => {
                    Ask(types[thread]);
                    return true;
                });

            var errorsDuring = errors.Count;
            var wrongDuring = wrong;

            // on another thread, so that a damaged cache cannot hang the test
            var again = new Worker<bool>(
                () => {
                    foreach (var asked in types) {
                        Ask(asked);
                    }

                    return true;
                });
            Assert.That(again.Result, Is.True);

            Assert.That(errorsDuring, Is.Zero, "calls that threw during the first sights");
            Assert.That(wrongDuring, Is.Zero, "wrong answers during the first sights");
            Assert.That(errors.Count, Is.Zero, "calls that threw afterwards");
            Assert.That(wrong, Is.Zero, "wrong answers afterwards");
        }

        [TestCase(PausePoint.LookingUp)]
        [TestCase(PausePoint.WorkingOutANewAnswer)]
        public void AnsweredTypeCompletesWhileAnotherLookupIsPaused(PausePoint pausePoint)
        {
            var stringKeyed = StringKeyed();
            var intKeyed = IntKeyed();
            Assert.That(stringKeyed.IsGenericStringDictionary(), Is.True);
            Assert.That(intKeyed.IsGenericStringDictionary(), Is.False);

            var pause = new Pause();
            var probe = new ProbeType(StringKeyed());
            if (pausePoint == PausePoint.LookingUp) {
                probe.OnHashCode = pause.Hit;
            }
            else {
                probe.OnGetInterfaces = pause.Hit;
            }

            var answers = CacheProbes.WhilePaused(
                pause,
                () => probe.IsGenericStringDictionary(),
                () => (stringKeyed.IsGenericStringDictionary(), intKeyed.IsGenericStringDictionary()));

            Assert.That(answers, Is.EqualTo((true, false)));
        }
    }
}
