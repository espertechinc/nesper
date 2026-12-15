using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using com.espertech.esper.common.@internal.util;
using com.espertech.esper.compat.magic;

namespace NEsper.Benchmarks.Contention;

/// <summary>
/// MagicType's static caches: TypeCacheLock (GetCachedType) and AccessorCacheLock
/// (GetLambdaAccessor), both MonitorSlimLock around a Dictionary. Threads look up already-cached
/// entries (the steady state). MagicMarker's list-factory cache and SimpleTypeCasterAnyType (the
/// cast behind a "cast(x, SomeInterface)" expression) are measured the same way; baselines are a ConcurrentDictionary and an unlocked Dictionary read.
/// </summary>
public static class MagicTypeScenario
{
    public const string AllVariants = "dictionary-unlocked,concurrent-dictionary,MagicType.GetCachedType,concurrent-dictionary-accessor,MagicType.GetLambdaAccessor,MagicMarker.GetListFactory,SimpleTypeCasterAnyType.Cast";

    private static readonly Type[] Types = {
        typeof(string), typeof(int), typeof(long), typeof(double), typeof(DateTime), typeof(Uri),
        typeof(List<int>), typeof(Dictionary<string, object>), typeof(TradeEvent), typeof(Version),
        typeof(TimeSpan), typeof(Guid), typeof(decimal), typeof(object), typeof(Exception), typeof(Random)
    };

    private static readonly Type[] ListTypes = {
        typeof(List<int>), typeof(List<string>), typeof(List<long>), typeof(List<double>)
    };

    private static readonly MethodInfo[] Getters = typeof(TradeEvent).GetProperties()
        .Select(p => p.GetGetMethod()!).ToArray();

    public static void Run(Options options)
    {
        var outer = options.GetInt("outer", 0);
        Report.Header($"magictype: lookups of cached entries, outer={outer} units", options);

        // Warm the caches so every measured lookup is a hit.
        foreach (var t in Types) MagicType.GetCachedType(t);
        foreach (var m in Getters) MagicType.GetLambdaAccessor(m);
        foreach (var t in ListTypes) MagicMarker.SingletonInstance.GetListFactory(t);
        var caster = new SimpleTypeCasterAnyType(typeof(IFormattable));
        object[] castable = { 1, 2L, 3.0, 4m };
        foreach (var o in castable) caster.Cast(o);
        var plain = Types.ToDictionary(t => t, MagicType.GetCachedType);
        var concurrent = new ConcurrentDictionary<Type, MagicType>(plain);
        var accessors = new ConcurrentDictionary<MethodInfo, Func<object, object>>(
            Getters.ToDictionary(m => m, MagicType.GetLambdaAccessor));

        foreach (var variant in options.Variants(AllVariants)) {
            Func<int, object> lookup = variant switch {
                "dictionary-unlocked" => i => plain[Types[i & 15]],
                "concurrent-dictionary" => i => concurrent.GetOrAdd(Types[i & 15], MagicType.GetCachedType),
                "MagicType.GetCachedType" => i => MagicType.GetCachedType(Types[i & 15]),
                "MagicType.GetLambdaAccessor" => i => MagicType.GetLambdaAccessor(Getters[i % Getters.Length]),
                "concurrent-dictionary-accessor" => i => accessors.GetOrAdd(Getters[i % Getters.Length], MagicType.GetLambdaAccessor),
                "MagicMarker.GetListFactory" => i => MagicMarker.SingletonInstance.GetListFactory(ListTypes[i & 3]),
                "SimpleTypeCasterAnyType.Cast" => i => caster.Cast(castable[i & 3]),
                _ => throw new ArgumentException("unknown variant " + variant)
            };
            foreach (var threads in options.Threads) {
                var r = Runner.Run("magictype", variant, threads, options.Seconds, _ => stop => {
                    var result = new ThreadResult();
                    var i = 0;
                    while (!stop.Stop) {
                        var t0 = Stopwatch.GetTimestamp();
                        lookup(i++);
                        result.WaitTicks += Stopwatch.GetTimestamp() - t0; // whole lookup, lock included
                        Work.Spin(outer);
                        result.Ops++;
                    }
                    return result;
                });
                r.Extra = $"outer={outer};wait_fraction=whole lookup";
                Report.Row(r, variant.EndsWith("accessor") || variant.EndsWith("Accessor") ? "concurrent-dictionary-accessor" : "concurrent-dictionary");
            }
        }
    }
}
