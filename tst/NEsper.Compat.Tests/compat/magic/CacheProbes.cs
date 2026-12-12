using System;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;

using NUnit.Framework;

namespace com.espertech.esper.compat.magic
{
    /// <summary>
    /// Shared support for the tests of the type caches: threads that can be held at a known point, and
    /// cache keys that no other test has used.
    /// </summary>
    internal static class CacheProbes
    {
        /// <summary>
        /// Exists only so that a wrong build fails instead of hanging.
        /// </summary>
        public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

        private static readonly ModuleBuilder Module = AssemblyBuilder
            .DefineDynamicAssembly(new AssemblyName("CacheProbeTypes"), AssemblyBuilderAccess.Run)
            .DefineDynamicModule("CacheProbeTypes");

        private static int _typeCount;

        /// <summary>
        /// Returns a class that nothing has seen before.
        /// </summary>
        public static Type NewType(Type parent = null)
        {
            lock (Module) {
                var name = "Probe" + (++_typeCount);
                return Module.DefineType(name, TypeAttributes.Public, parent ?? typeof(object)).CreateType();
            }
        }

        /// <summary>
        /// Runs <paramref name="pausedWork"/> on another thread until it reaches the pause, then runs
        /// <paramref name="lookup"/> while that thread is still held there.
        /// </summary>
        public static T WhilePaused<T>(Pause pause, Action pausedWork, Func<T> lookup)
        {
            var paused = new Worker<bool>(
                () => {
                    pausedWork();
                    return true;
                });

            try {
                pause.WaitUntilReached();
                var other = new Worker<T>(lookup);
                Assert.That(
                    other.Join(Limit),
                    Is.True,
                    "the lookup did not complete while another thread was paused");
                return other.Result;
            }
            finally {
                pause.Release();
                paused.Join(Limit);
            }
        }

        /// <summary>
        /// Runs the action on several threads that leave a barrier together, and returns what each produced.
        /// </summary>
        public static T[] Together<T>(int count, Func<int, T> action)
        {
            var barrier = new Barrier(count);
            var workers = new Worker<T>[count];
            for (var i = 0; i < count; i++) {
                var index = i;
                workers[i] = new Worker<T>(
                    () => {
                        barrier.SignalAndWait(Limit);
                        return action(index);
                    });
            }

            var results = new T[count];
            for (var i = 0; i < count; i++) {
                results[i] = workers[i].Result;
            }

            return results;
        }
    }

    internal sealed class Pause
    {
        private readonly ManualResetEventSlim _reached = new ManualResetEventSlim();
        private readonly ManualResetEventSlim _release = new ManualResetEventSlim();

        public void Hit()
        {
            _reached.Set();
            _release.Wait(TimeSpan.FromSeconds(60));
        }

        public void WaitUntilReached()
        {
            Assert.That(
                _reached.Wait(CacheProbes.Limit),
                Is.True,
                "the other thread did not reach its pause point");
        }

        public void Release()
        {
            _release.Set();
        }
    }

    internal sealed class Worker<T>
    {
        private readonly Thread _thread;
        private T _result;
        private Exception _error;

        public Worker(Func<T> action)
        {
            _thread = new Thread(
                () => {
                    try {
                        _result = action();
                    }
                    catch (Exception e) {
                        _error = e;
                    }
                }) {
                IsBackground = true
            };
            _thread.Start();
        }

        public bool IsBlockedOrFinished =>
            (_thread.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) != 0;

        public bool Join(TimeSpan limit)
        {
            return _thread.Join(limit);
        }

        public T Result {
            get {
                Assert.That(Join(CacheProbes.Limit), Is.True, "a thread did not finish");
                if (_error != null) {
                    ExceptionDispatchInfo.Capture(_error).Throw();
                }

                return _result;
            }
        }
    }

    internal sealed class ProbeException : Exception
    {
        public ProbeException() : base("probe failure")
        {
        }
    }

    /// <summary>
    /// A type key that runs a hook when a cache hashes it, reads its base type or reads its interfaces.
    /// </summary>
    internal sealed class ProbeType : TypeDelegator
    {
        public ProbeType(Type underlying) : base(underlying)
        {
        }

        public Action OnHashCode { get; set; }

        public Action OnBaseType { get; set; }

        public Action OnGetInterfaces { get; set; }

        public override Type BaseType {
            get {
                OnBaseType?.Invoke();
                return base.BaseType;
            }
        }

        public override Type[] GetInterfaces()
        {
            OnGetInterfaces?.Invoke();
            return base.GetInterfaces();
        }

        public override int GetHashCode()
        {
            OnHashCode?.Invoke();
            return base.GetHashCode();
        }
    }

    /// <summary>
    /// A method key that runs a hook when a cache hashes it or reads its declaring type.
    /// </summary>
    internal sealed class ProbeMethod : MethodInfo
    {
        public Action OnHashCode { get; set; }

        public Action OnDeclaringType { get; set; }

        public override Type DeclaringType {
            get {
                OnDeclaringType?.Invoke();
                return typeof(object);
            }
        }

        public override string Name => "GetProbe";

        public override Type ReflectedType => typeof(object);

        public override Type ReturnType => typeof(string);

        public override MethodAttributes Attributes => MethodAttributes.Public;

        public override RuntimeMethodHandle MethodHandle => throw new NotSupportedException();

        public override ICustomAttributeProvider ReturnTypeCustomAttributes => throw new NotSupportedException();

        public override MethodInfo GetBaseDefinition()
        {
            return this;
        }

        public override object[] GetCustomAttributes(bool inherit)
        {
            return Array.Empty<object>();
        }

        public override object[] GetCustomAttributes(Type attributeType, bool inherit)
        {
            return Array.Empty<object>();
        }

        public override bool IsDefined(Type attributeType, bool inherit)
        {
            return false;
        }

        public override MethodImplAttributes GetMethodImplementationFlags()
        {
            return MethodImplAttributes.IL;
        }

        public override ParameterInfo[] GetParameters()
        {
            return Array.Empty<ParameterInfo>();
        }

        public override object Invoke(
            object obj,
            BindingFlags invokeAttr,
            Binder binder,
            object[] parameters,
            CultureInfo culture)
        {
            throw new NotSupportedException();
        }

        public override bool Equals(object obj)
        {
            return ReferenceEquals(this, obj);
        }

        public override int GetHashCode()
        {
            OnHashCode?.Invoke();
            return RuntimeHelpers.GetHashCode(this);
        }
    }
}
