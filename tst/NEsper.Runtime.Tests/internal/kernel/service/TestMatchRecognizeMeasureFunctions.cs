///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System.Collections.Generic;
using System.Linq;

using com.espertech.esper.common.client;
using com.espertech.esper.compiler.client;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
    /// <summary>
    /// Functions in the measures of <c>match_recognize</c>. Unless a case says otherwise, the one match has the
    /// <c>B</c> events with <c>N</c> 10, 30 and 20.
    /// </summary>
    [TestFixture]
    public class TestMatchRecognizeMeasureFunctions
    {
        private const string INDEX_MESSAGE = "requires an index that is a single constant number, zero or greater";

        private static readonly (int, int)[] Events = { (10, 1), (10, 2), (30, 4), (20, 2), (40, 8) };
        private static readonly (int, int)[] TiedEvents = { (10, 1), (30, 5), (30, 2), (10, 4), (40, 8) };

        public enum IndexCase
        {
            First,
            Last,
            OfAnExpression,
            WithAndWithoutIndex,
            FirstNegative,
            LastNegative,
            NotAConstant,
            ConstantVariable,
            PreconfiguredConstantVariable,
            PreconfiguredNegativeConstantVariable
        }

        [Test]
        public void FirstAndLastUseTheirIndex([Values] IndexCase measures)
        {
            switch (measures) {
                case IndexCase.First:
                    CheckMeasures("first(B.N,0), first(B.N,1), first(B.N,2), first(B.N,3)", 10, 30, 20, null);
                    break;
                case IndexCase.Last:
                    CheckMeasures("last(B.N,0), last(B.N,1), last(B.N,2), last(B.N,3)", 20, 30, 10, null);
                    break;
                case IndexCase.OfAnExpression:
                    CheckMeasures("first(B.N+1,1), last(B.N+1,2)", 31, 11);
                    break;
                case IndexCase.WithAndWithoutIndex:
                    CheckMeasures("first(B.N), first(B.N,1), last(B.N), last(B.N,1), sum(B.N)", 10, 30, 20, 30, 60);
                    break;
                case IndexCase.FirstNegative:
                    CheckRefused("first(B.N,-1)", INDEX_MESSAGE);
                    break;
                case IndexCase.LastNegative:
                    CheckRefused("last(B.N,-1)", INDEX_MESSAGE);
                    break;
                case IndexCase.NotAConstant:
                    CheckRefused("first(B.N, A.N-9)", INDEX_MESSAGE);
                    break;
                case IndexCase.ConstantVariable:
                    CheckConstantVariableAsIndex();
                    break;
                case IndexCase.PreconfiguredConstantVariable:
                    CheckPreconfiguredVariableAsIndex(1, 30, 30);
                    break;
                default:
                    CheckPreconfiguredVariableAsIndex(-1, null, null);
                    break;
            }
        }

        private static void CheckConstantVariableAsIndex()
        {
            using (var runtime = new SupportItemRuntime()) {
                runtime.Deploy(
                    "create constant variable int matchIndex = 1;\n" +
                    Statement("(2,4)", "first(B.N,matchIndex)|last(B.N,matchIndex)"),
                    _ => null,
                    "c0",
                    "c1");
                runtime.Send(Events);

                Assert.That(runtime.Rows, Is.EqualTo(new[] { new object[] { 30, 30 } }));
            }
        }

        /// <summary>The value of a variable from the configuration is not known to the compiler.</summary>
        private static void CheckPreconfiguredVariableAsIndex(
            int index,
            params object[] expected)
        {
            using (var runtime = new SupportItemRuntime(
                       configuration => configuration.Common.AddVariable("matchIndex", typeof(int), index, true))) {
                runtime.Deploy(
                    Statement("(2,4)", "first(B.N,matchIndex)|last(B.N,matchIndex)"),
                    _ => null,
                    "c0",
                    "c1");
                runtime.Send(Events);

                Assert.That(runtime.Rows, Is.EqualTo(new[] { expected }));
            }
        }

        public enum SortedCase
        {
            MaxByAndMinBy,
            Ever,
            Descending,
            SeveralCriteria,
            WholeEvent
        }

        [Test]
        public void MaxByAndMinByGiveTheEventOfTheLargestAndSmallestValue([Values] SortedCase measures)
        {
            switch (measures) {
                case SortedCase.MaxByAndMinBy:
                    CheckMeasures("maxby(B.N).M, minby(B.N).M", 4, 2);
                    break;
                case SortedCase.Ever:
                    CheckMeasures("maxbyever(B.N).M, minbyever(B.N).M", 4, 2);
                    break;
                case SortedCase.Descending:
                    CheckMeasures("maxby(B.N).M, maxby(B.N desc).M, sum(B.N)", 4, 2, 60);
                    break;
                case SortedCase.WholeEvent:
                    CheckWholeEventOfTheLargest();
                    break;
                default:
                    CheckMeasures(
                        TiedEvents,
                        "(2,4,5)",
                        "maxby(B.N).M, maxby(B.N, B.M).M, maxby(B.N, B.M desc).M, minby(B.N, B.M).M",
                        5,
                        5,
                        2,
                        4);
                    break;
            }
        }

        private static void CheckWholeEventOfTheLargest()
        {
            var row = RunMeasures(Events, "(2,4)", "maxby(B.N)", 1).Single();

            var value = row[0] is EventBean bean ? bean.Underlying : row[0];
            Assert.That(value, Is.InstanceOf<IDictionary<string, object>>(), "the value is the whole event");
            var item = (IDictionary<string, object>) value;
            Assert.That(new[] { item["N"], item["M"] }, Is.EqualTo(new object[] { 30, 4 }));
        }

        public enum FilterCase
        {
            SumNamedAndUnnamed,
            SumOfOtherProperty,
            Count,
            MaxAndMin,
            Average,
            Distinct,
            FirstAndLast,
            MaxBy,
            TwoFilters
        }

        [Test]
        public void NamedFilterLimitsTheAggregatedEvents([Values] FilterCase measures)
        {
            switch (measures) {
                case FilterCase.SumNamedAndUnnamed:
                    CheckMeasures("sum(B.N, filter: B.N>10), sum(B.N, B.N>10)", 50, 50);
                    break;
                case FilterCase.SumOfOtherProperty:
                    CheckMeasures("sum(B.N, filter: B.M=2)", 30);
                    break;
                case FilterCase.Count:
                    CheckMeasures("count(B.N, filter: B.N>10)", 2);
                    break;
                case FilterCase.MaxAndMin:
                    CheckMeasures("max(B.N, filter: B.N<30), min(B.N, filter: B.N>10)", 20, 20);
                    break;
                case FilterCase.Average:
                    CheckMeasures("avg(B.N, filter: B.N>10)", 25d);
                    break;
                case FilterCase.Distinct:
                    CheckMeasures("sum(distinct B.M, filter: B.N<30), sum(B.M, filter: B.N<30)", 2, 4);
                    break;
                case FilterCase.FirstAndLast:
                    CheckMeasures(
                        "first(B.N, filter: B.N>10), first(B.N, 1, filter: B.N>10), last(B.N, filter: B.N>20)",
                        30,
                        20,
                        30);
                    break;
                case FilterCase.MaxBy:
                    CheckMeasures("maxby(B.N, filter: B.N<30).N", 20);
                    break;
                default:
                    CheckMeasures("sum(B.N, filter: B.N>10), sum(B.N, filter: B.N>20)", 50, 30);
                    break;
            }
        }

        public enum OuterJoinCase
        {
            MaxByInOuterJoin,
            MaxByEverInOuterJoin,
            EverInMeasures
        }

        [Test]
        public void SeveralSortCriteriaCompileInAnOuterJoin([Values] OuterJoinCase form)
        {
            if (form == OuterJoinCase.EverInMeasures) {
                CheckMeasures(TiedEvents, "(2,4,5)", "maxbyever(B.N, B.M).M, minbyever(B.N desc).M", 5, 5);
                return;
            }

            var function = form == OuterJoinCase.MaxByInOuterJoin
                ? "maxby(b.N, b.M desc)"
                : "maxbyever(b.N, b.M)";
            var second = form == OuterJoinCase.MaxByInOuterJoin ? 2 : 5;

            using (var runtime = new SupportItemRuntime()) {
                runtime.Deploy(
                    "@name('s') select " + function + ".M as x " +
                    "from Item(M<3)#length_batch(1) as a " +
                    "left outer join Item(M in (2,4,5))#keepall as b on a.N=b.N",
                    _ => null,
                    "x");
                runtime.Send(TiedEvents);

                Assert.That(runtime.Rows, Is.EqualTo(new[] { new object[] { null }, new object[] { second } }));
            }
        }

        public enum RefusedCase
        {
            Window,
            Sorted,
            SubselectInNamedFilter,
            AggregationInNamedFilter
        }

        [Test]
        public void RefusedMeasuresKeepTheirMessage([Values] RefusedCase refused)
        {
            switch (refused) {
                case RefusedCase.Window:
                    CheckRefused(
                        "window(B.N)",
                        "The 'window' aggregation function requires that the aggregated events provide a remove stream");
                    break;
                case RefusedCase.Sorted:
                    CheckRefused(
                        "sorted(B.N)",
                        "The 'sorted' aggregation function requires that a data window is declared for the stream");
                    break;
                case RefusedCase.SubselectInNamedFilter:
                    CheckRefused(
                        "sum(B.N, filter: exists (select * from Item#lastevent))",
                        "Subselects not allowed within group-by");
                    break;
                default:
                    CheckRefused(
                        "sum(B.N, filter: sum(B.N)>15)",
                        "Group-by expressions cannot contain aggregate functions");
                    break;
            }
        }

        [Test]
        public void LookAlikeAggregationsInMeasuresGiveTheirOwnValues()
        {
            CheckMeasures("sum(B.N+1), sum(B.N+2)", 63, 66);
        }

        private static string Statement(
            string bValues,
            string measures)
        {
            var named = measures.Split('|').Select((measure, i) => measure + " as c" + i);
            return "@name('s') select * from Item match_recognize (" +
                   "  measures " + string.Join(", ", named) +
                   "  pattern (A B B B C)" +
                   "  define A as A.M = 1, B as B.M in " + bValues + ", C as C.M = 8)";
        }

        /// <summary>Splits a list of measures at the commas that are outside parentheses.</summary>
        private static string SeparateMeasures(string measures)
        {
            var depth = 0;
            var characters = measures.ToCharArray();
            for (var i = 0; i < characters.Length; i++) {
                if (characters[i] == '(') {
                    depth++;
                }
                else if (characters[i] == ')') {
                    depth--;
                }
                else if (characters[i] == ',' && depth == 0) {
                    characters[i] = '|';
                }
            }

            return new string(characters);
        }

        private static List<object[]> RunMeasures(
            (int, int)[] events,
            string bValues,
            string measures,
            int count)
        {
            using (var runtime = new SupportItemRuntime()) {
                runtime.Deploy(
                    Statement(bValues, SeparateMeasures(measures)),
                    _ => null,
                    Enumerable.Range(0, count).Select(i => "c" + i).ToArray());
                runtime.Send(events);
                return runtime.Rows;
            }
        }

        private static void CheckMeasures(
            string measures,
            params object[] expected)
        {
            CheckMeasures(Events, "(2,4)", measures, expected);
        }

        private static void CheckMeasures(
            (int, int)[] events,
            string bValues,
            string measures,
            params object[] expected)
        {
            var rows = RunMeasures(events, bValues, measures, expected.Length);

            Assert.That(rows, Is.EqualTo(new[] { expected }));
        }

        private static void CheckRefused(
            string measure,
            string message)
        {
            var exception = Assert.Throws<EPCompileException>(
                () => RunMeasures(Events, "(2,4)", measure, 1));

            Assert.That(exception.Message, Does.Contain(message));
        }
    }
}
