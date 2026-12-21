namespace com.espertech.esper.runtime.compiler.support
{
    /// <summary>
    /// Sources of the libraries that tests emit. Every build gets a namespace equal to its library name.
    /// </summary>
    internal static class SupportDependencyLibraries
    {
        public static string Event(
            string name,
            string valType = "int",
            string twice = "Val * 2",
            bool other = true)
        {
            var otherProperty = other ? "public int Other { get; set; }" : "";
            var twiceType = valType == "string" ? "string" : valType;
            return $"namespace {name} {{ public class Ev {{ " +
                   $"public {valType} Val {{ get; set; }} {otherProperty} " +
                   $"public {twiceType} Twice => {twice}; }} }}";
        }

        public static string Constant(string name, int value)
        {
            return $"namespace {name} {{ public static class Limits {{ public const int Max = {value}; }} }}";
        }

        public static string Counter(string name)
        {
            return $"namespace {name} {{ public static class Counter {{ public static int Calls; " +
                   "public static int Next() { return ++Calls; } } }";
        }

        /// <summary>A single-row function and an aggregation function (sum of ints).</summary>
        public static string Functions(string name)
        {
            return @"
using System;
using com.espertech.esper.common.client.hook.aggfunc;
using com.espertech.esper.common.client.hook.forgeinject;
namespace " + name + @" {
  public static class Fn { public static int Twice(int value) { return value * 2; } }
  public class TotalForge : AggregationFunctionForge {
    public string FunctionName { set { } }
    public void Validate(AggregationFunctionValidationContext context) { }
    public Type ValueType { get { return typeof(int); } }
    public AggregationFunctionMode AggregationFunctionMode {
      get {
        var mode = new AggregationFunctionModeManaged();
        mode.SetInjectionStrategyAggregationFunctionFactory(
          new InjectionStrategyClassNewInstance(typeof(TotalFactory).FullName));
        return mode;
      }
    }
  }
  public class TotalFactory : AggregationFunctionFactory {
    public AggregationFunction NewAggregator(AggregationFunctionFactoryContext context) { return new Total(); }
  }
  public class Total : AggregationFunction {
    private int _total;
    public void Enter(object value) { _total += (int) value; }
    public void Leave(object value) { _total -= (int) value; }
    public object Value { get { return _total; } }
    public void Clear() { _total = 0; }
  }
}";
        }
    }
}
