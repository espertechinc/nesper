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

using NUnit.Framework;

namespace com.espertech.esper.compat.collections
{
    /// <summary>
    /// Removal from <see cref="ArrayDeque{T}"/> through Remove, RemoveAt and both RemoveWhere
    /// overloads, in unwrapped and wrapped buffer layouts. All layouts use capacity 8.
    /// </summary>
    [TestFixture]
    public class ArrayDequeTests
    {
        private const int Capacity = 8;

        // ---------------------------------------------------------------- layouts

        /// <summary>U: [a,b,c,d,e], unwrapped, head 0, tail 5.</summary>
        private static ArrayDeque<string> LayoutU()
        {
            var deque = new ArrayDeque<string>(Capacity);
            foreach (var item in new[] { "a", "b", "c", "d", "e" }) {
                deque.AddLast(item);
            }

            AssertLayout(deque, new[] { "a", "b", "c", "d", "e" });
            return deque;
        }

        /// <summary>W: [6,a,b,c,d,e], wrapped, head 5, tail 3; low segment c@0 d@1 e@2.</summary>
        private static ArrayDeque<string> LayoutW()
        {
            var deque = Wrapped(6, 5, new[] { "a", "b", "c", "d", "e" });
            AssertLayout(deque, new[] { "6", "a", "b", "c", "d", "e" });
            return deque;
        }

        /// <summary>W4: [6,a,b,c,d], wrapped, head 5, tail 2; low segment c@0 d@1.</summary>
        private static ArrayDeque<string> LayoutW4()
        {
            var deque = Wrapped(6, 5, new[] { "a", "b", "c", "d" });
            AssertLayout(deque, new[] { "6", "a", "b", "c", "d" });
            return deque;
        }

        /// <summary>T0: [a,b,c], head 5, tail 0.</summary>
        private static ArrayDeque<string> LayoutT0()
        {
            var deque = Wrapped(5, 5, new[] { "a", "b", "c" });
            AssertLayout(deque, new[] { "a", "b", "c" });
            return deque;
        }

        /// <summary>H7: [a,b,c], head 7 (last slot), tail 2; low segment b@0 c@1.</summary>
        private static ArrayDeque<string> LayoutH7()
        {
            var deque = Wrapped(7, 7, new[] { "a", "b", "c" });
            AssertLayout(deque, new[] { "a", "b", "c" });
            return deque;
        }

        /// <summary>E: empty.</summary>
        private static ArrayDeque<string> LayoutE()
        {
            var deque = new ArrayDeque<string>(Capacity);
            AssertLayout(deque, new string[0]);
            return deque;
        }

        private static readonly IDictionary<string, string[]> LayoutContents = new Dictionary<string, string[]> {
            { "U", new[] { "a", "b", "c", "d", "e" } },
            { "W", new[] { "6", "a", "b", "c", "d", "e" } },
            { "W4", new[] { "6", "a", "b", "c", "d" } },
            { "T0", new[] { "a", "b", "c" } },
            { "H7", new[] { "a", "b", "c" } },
            { "E", new string[0] },
        };

        /// <summary>
        /// Adds "1".."fill", removes the first "drop" of them, then adds the given items.
        /// </summary>
        private static ArrayDeque<string> Wrapped(int fill, int drop, string[] items)
        {
            var deque = new ArrayDeque<string>(Capacity);
            for (var i = 1; i <= fill; i++) {
                deque.AddLast(i.ToString());
            }

            for (var i = 0; i < drop; i++) {
                deque.RemoveFirst();
            }

            foreach (var item in items) {
                deque.AddLast(item);
            }

            return deque;
        }

        private static void AssertLayout(ArrayDeque<string> deque, string[] expected)
        {
            Assert.That(deque.ToArray(), Is.EqualTo(expected), "layout setup contents");
            Assert.That(deque.Count, Is.EqualTo(expected.Length), "layout setup count");
        }

        private static string[] Without(string[] items, string item)
        {
            var list = items.ToList();
            list.Remove(item);
            return list.ToArray();
        }

        private static string[] WithoutAt(string[] items, int index)
        {
            var list = items.ToList();
            list.RemoveAt(index);
            return list.ToArray();
        }

        // ---------------------------------------------------------------- call bound

        /// <summary>
        /// Calls RemoveWhere with a predicate that fails the test when it is called more times than
        /// the deque held items, so a removal loop that never ends fails instead of hanging.
        /// </summary>
        private static void BoundedRemoveWhere(
            ArrayDeque<string> deque,
            Func<string, bool> predicate,
            Action<string> onRemoveItem = null)
        {
            var limit = deque.Count;
            var calls = 0;
            Func<string, bool> bounded = x => {
                if (++calls > limit) {
                    Assert.Fail("RemoveWhere called its predicate more than " + limit + " times");
                }

                return predicate(x);
            };
            if (onRemoveItem == null) {
                deque.RemoveWhere(bounded);
            }
            else {
                deque.RemoveWhere(bounded, onRemoveItem);
            }
        }

        private static void BoundedRemoveWhere(
            ArrayDeque<string> deque,
            Func<string, Continuation, bool> handler,
            Action<string> onRemoveItem = null)
        {
            var limit = deque.Count;
            var calls = 0;
            Func<string, Continuation, bool> bounded = (x, c) => {
                if (++calls > limit) {
                    Assert.Fail("RemoveWhere called its handler more than " + limit + " times");
                }

                return handler(x, c);
            };
            if (onRemoveItem == null) {
                deque.RemoveWhere(bounded);
            }
            else {
                deque.RemoveWhere(bounded, onRemoveItem);
            }
        }

        // ---------------------------------------------------------------- full check

        /// <summary>
        /// Checks the deque holds exactly <paramref name="expected"/>, in order, through every
        /// read path, and that it still adds and drains correctly afterwards.
        /// </summary>
        private static void Check(ArrayDeque<string> deque, string[] expected)
        {
            Assert.That(deque.ToArray(), Is.EqualTo(expected), "enumeration after removal");
            Assert.That(deque.Count, Is.EqualTo(expected.Length), "count after removal");
            Assert.That(deque.Array, Is.EqualTo(expected), "array after removal");
            if (expected.Length > 0) {
                Assert.That(deque.First, Is.EqualTo(expected[0]), "first after removal");
                Assert.That(deque.Last, Is.EqualTo(expected[expected.Length - 1]), "last after removal");
            }

            var withZ = expected.Concat(new[] { "z" }).ToArray();
            deque.AddLast("z");
            Assert.That(deque.ToArray(), Is.EqualTo(withZ), "enumeration after a further add");

            var drained = new List<string>();
            while (deque.Count > 0 && drained.Count <= withZ.Length) {
                drained.Add(deque.RemoveFirst());
            }

            Assert.That(drained, Is.EqualTo(withZ), "items drained from the head");
            Assert.That(deque.Count, Is.EqualTo(0), "count after draining");
        }

        // ---------------------------------------------------------------- Remove(T)

        [TestCase("a")]
        [TestCase("c")]
        [TestCase("e")]
        public void Remove_Unwrapped(string item)
        {
            var deque = LayoutU();
            Assert.That(deque.Remove(item), Is.True);
            Check(deque, Without(LayoutContents["U"], item));
        }

        [TestCase("6")]
        [TestCase("a")]
        [TestCase("b")]
        public void Remove_WrappedHigh(string item)
        {
            var deque = LayoutW();
            Assert.That(deque.Remove(item), Is.True);
            Check(deque, Without(LayoutContents["W"], item));
        }

        [Test]
        public void Remove_WrappedLowFirst()
        {
            var deque = LayoutW();
            Assert.That(deque.Remove("c"), Is.True);
            Check(deque, new[] { "6", "a", "b", "d", "e" });
        }

        [Test]
        public void Remove_WrappedLowMiddle()
        {
            var deque = LayoutW();
            Assert.That(deque.Remove("d"), Is.True);
            Check(deque, new[] { "6", "a", "b", "c", "e" });
        }

        [Test]
        public void Remove_WrappedLowLast()
        {
            var deque = LayoutW();
            Assert.That(deque.Remove("e"), Is.True);
            Check(deque, new[] { "6", "a", "b", "c", "d" });
        }

        [Test]
        public void Remove_DoneWhenExample()
        {
            var deque = LayoutW4();
            Assert.That(deque.Remove("d"), Is.True);
            Check(deque, new[] { "6", "a", "b", "c" });
        }

        [TestCase("a")]
        [TestCase("b")]
        [TestCase("c")]
        public void Remove_HeadAtLastSlot(string item)
        {
            var deque = LayoutH7();
            Assert.That(deque.Remove(item), Is.True);
            Check(deque, Without(LayoutContents["H7"], item));
        }

        [TestCase("a")]
        [TestCase("b")]
        [TestCase("c")]
        public void Remove_TailAtZero(string item)
        {
            var deque = LayoutT0();
            Assert.That(deque.Remove(item), Is.True);
            Check(deque, Without(LayoutContents["T0"], item));
        }

        [Test]
        public void Remove_Absent()
        {
            var deque = LayoutW();
            Assert.That(deque.Remove("x"), Is.False);
            Check(deque, new[] { "6", "a", "b", "c", "d", "e" });
        }

        [Test]
        public void Remove_DuplicateRemovesFirstOnly()
        {
            var deque = LayoutU();
            deque.AddLast("a");
            Assert.That(deque.Remove("a"), Is.True);
            Check(deque, new[] { "b", "c", "d", "e", "a" });
        }

        [Test]
        public void Remove_EmptyDequeNull()
        {
            var deque = LayoutE();
            Assert.That(deque.Remove(null), Is.False);
            Assert.That(deque.Count, Is.EqualTo(0));
            Check(deque, new string[0]);
        }

        [Test]
        public void Remove_EmptyDequeValue()
        {
            var deque = LayoutE();
            Assert.That(deque.Remove("x"), Is.False);
            Check(deque, new string[0]);
        }

        // ---------------------------------------------------------------- RemoveAt(int)

        [TestCase(0)]
        [TestCase(2)]
        [TestCase(4)]
        public void RemoveAt_Unwrapped(int index)
        {
            var deque = LayoutU();
            deque.RemoveAt(index);
            Check(deque, WithoutAt(LayoutContents["U"], index));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public void RemoveAt_WrappedHigh(int index)
        {
            var deque = LayoutW();
            deque.RemoveAt(index);
            Check(deque, WithoutAt(LayoutContents["W"], index));
        }

        [Test]
        public void RemoveAt_WrappedLowFirst()
        {
            var deque = LayoutW();
            deque.RemoveAt(3);
            Check(deque, new[] { "6", "a", "b", "d", "e" });
        }

        [Test]
        public void RemoveAt_WrappedLowMiddle()
        {
            var deque = LayoutW();
            deque.RemoveAt(4);
            Check(deque, new[] { "6", "a", "b", "c", "e" });
        }

        [Test]
        public void RemoveAt_WrappedLowLast()
        {
            var deque = LayoutW();
            deque.RemoveAt(5);
            Check(deque, new[] { "6", "a", "b", "c", "d" });
        }

        [Test]
        public void RemoveAt_DoneWhenExample()
        {
            var deque = LayoutW4();
            deque.RemoveAt(4);
            Check(deque, new[] { "6", "a", "b", "c" });
        }

        [TestCase(-1)]
        [TestCase(6)]
        public void RemoveAt_OutOfRange(int index)
        {
            var deque = LayoutW();
            Assert.Throws<ArgumentOutOfRangeException>(() => deque.RemoveAt(index));
            Check(deque, new[] { "6", "a", "b", "c", "d", "e" });
        }

        [Test]
        public void RemoveAt_EmptyDeque()
        {
            var deque = LayoutE();
            Assert.Throws<ArgumentOutOfRangeException>(() => deque.RemoveAt(0));
            Check(deque, new string[0]);
        }

        // ---------------------------------------------------------------- RemoveWhere(predicate)

        [Test]
        public void RemoveWhere_UnwrappedSingle()
        {
            var deque = LayoutU();
            BoundedRemoveWhere(deque, x => x == "c");
            Check(deque, new[] { "a", "b", "d", "e" });
        }

        [Test]
        public void RemoveWhere_UnwrappedSeveral()
        {
            var deque = LayoutU();
            BoundedRemoveWhere(deque, x => x == "a" || x == "e");
            Check(deque, new[] { "b", "c", "d" });
        }

        [Test]
        public void RemoveWhere_WrappedLowMiddle()
        {
            var deque = LayoutW();
            BoundedRemoveWhere(deque, x => x == "d");
            Check(deque, new[] { "6", "a", "b", "c", "e" });
        }

        [Test]
        public void RemoveWhere_AcrossSegments()
        {
            var deque = LayoutW();
            BoundedRemoveWhere(deque, x => x == "a" || x == "d");
            Check(deque, new[] { "6", "b", "c", "e" });
        }

        [Test]
        public void RemoveWhere_CalledOncePerItemTailAtZero()
        {
            var deque = LayoutT0();
            var seen = new List<string>();
            BoundedRemoveWhere(deque, x => {
                seen.Add(x);
                return x == "c";
            });
            Assert.That(seen, Is.EqualTo(new[] { "a", "b", "c" }), "predicate arguments");
            Check(deque, new[] { "a", "b" });
        }

        [Test]
        public void RemoveWhere_HeadAtLastSlot()
        {
            var deque = LayoutH7();
            var seen = new List<string>();
            BoundedRemoveWhere(deque, x => {
                seen.Add(x);
                return x == "a";
            });
            Assert.That(seen, Is.EqualTo(new[] { "a", "b", "c" }), "predicate arguments");
            Check(deque, new[] { "b", "c" });
        }

        [Test]
        public void RemoveWhere_RemoveAll()
        {
            var deque = LayoutW();
            BoundedRemoveWhere(deque, _ => true);
            Check(deque, new string[0]);
        }

        [Test]
        public void RemoveWhere_NoneMatch()
        {
            var deque = LayoutW();
            var seen = new List<string>();
            BoundedRemoveWhere(deque, x => {
                seen.Add(x);
                return false;
            });
            Assert.That(seen, Is.EqualTo(LayoutContents["W"]), "predicate arguments");
            Check(deque, LayoutContents["W"]);
        }

        [Test]
        public void RemoveWhere_OnRemoveItemOrder()
        {
            var deque = LayoutW();
            var log = new List<string>();
            var removed = new List<string>();
            BoundedRemoveWhere(deque, 
                x => {
                    log.Add("test:" + x);
                    return x == "a" || x == "d";
                },
                x => {
                    log.Add("removed:" + x);
                    removed.Add(x);
                });
            Assert.That(removed, Is.EqualTo(new[] { "a", "d" }), "removed items");
            Assert.That(
                log,
                Is.EqualTo(new[] {
                    "test:6", "test:a", "removed:a", "test:b", "test:c", "test:d", "removed:d", "test:e"
                }),
                "order of predicate and removal callbacks");
            Check(deque, new[] { "6", "b", "c", "e" });
        }

        // ---------------------------------------------------------------- RemoveWhere(handler with continuation)

        [Test]
        public void RemoveWhereContinuation_WrappedLowMiddle()
        {
            var deque = LayoutW();
            BoundedRemoveWhere(deque, (x, c) => x == "d");
            Check(deque, new[] { "6", "a", "b", "c", "e" });
        }

        [Test]
        public void RemoveWhereContinuation_Stops()
        {
            var deque = LayoutW();
            var seen = new List<string>();
            var removed = new List<string>();
            BoundedRemoveWhere(deque, 
                (x, c) => {
                    seen.Add(x);
                    if (x == "c") {
                        c.Value = false;
                        return false;
                    }

                    return true;
                },
                x => removed.Add(x));
            Assert.That(seen, Is.EqualTo(new[] { "6", "a", "b", "c" }), "handler arguments");
            Assert.That(removed, Is.EqualTo(new[] { "6", "a", "b" }), "removed items");
            Check(deque, new[] { "c", "d", "e" });
        }

        [Test]
        public void RemoveWhereContinuation_StopAfterRemoving()
        {
            var deque = LayoutW();
            var seen = new List<string>();
            var removed = new List<string>();
            BoundedRemoveWhere(deque, 
                (x, c) => {
                    seen.Add(x);
                    if (x == "a") {
                        c.Value = false;
                        return true;
                    }

                    return false;
                },
                x => removed.Add(x));
            Assert.That(seen, Is.EqualTo(new[] { "6", "a" }), "handler arguments");
            Assert.That(removed, Is.EqualTo(new[] { "a" }), "removed items");
            Check(deque, new[] { "6", "b", "c", "d", "e" });
        }

        [Test]
        public void RemoveWhereContinuation_HeadAtLastSlot()
        {
            var deque = LayoutH7();
            var seen = new List<string>();
            BoundedRemoveWhere(deque, (x, c) => {
                seen.Add(x);
                return x == "a";
            });
            Assert.That(seen, Is.EqualTo(new[] { "a", "b", "c" }), "handler arguments");
            Check(deque, new[] { "b", "c" });
        }
    }
}
