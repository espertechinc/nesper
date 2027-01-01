///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
    /// <summary>
    /// Look-alike aggregations of the select-clause each have their own unnamed substitution parameter, and a
    /// repeat of one in another clause uses the same parameter.
    /// </summary>
    [TestFixture]
    public class TestAggregationSubstitutionParameter
    {
        private const string FROM = " from Item#length_batch(4) ";

        public enum LookAlike
        {
            Sum,
            SumOfAMethodCall,
            Filter,
            NamedFilter,
            SumWithOrderBy
        }

        [Test]
        public void LookAlikeAggregationsEachHaveTheirOwnUnnamedParameter([Values] LookAlike form)
        {
            var columns = new[] { "a", "b" };
            var values = new object[] { 1, 2 };

            string statement;
            object[][] expected;
            switch (form) {
                case LookAlike.Sum:
                    statement = "select sum(N+?::int) as a, sum(N+?::int) as b" + FROM;
                    expected = new[] { Row(74, 78) };
                    break;
                case LookAlike.SumOfAMethodCall:
                    statement = "select sum(Math.Abs(N+?::int)) as a, sum(Math.Abs(N+?::int)) as b" + FROM;
                    expected = new[] { Row(74, 78) };
                    break;
                case LookAlike.Filter:
                    statement = "select sum(N, N>?::int) as a, sum(N, N>?::int) as b" + FROM;
                    values = new object[] { 1, 20 };
                    expected = new[] { Row(70, 30) };
                    break;
                case LookAlike.NamedFilter:
                    statement = "select sum(N, filter: N>?::int) as a, sum(N, filter: N>?::int) as b" + FROM;
                    values = new object[] { 1, 20 };
                    expected = new[] { Row(70, 30) };
                    break;
                default:
                    statement = "select N, sum(M*?::int) as a, sum(M*?::int) as b" + FROM +
                                "group by N order by sum(M*?::int) desc";
                    columns = new[] { "N", "a", "b" };
                    values = new object[] { 1, -2 };
                    expected = new[] { Row(30, 4, -8), Row(10, 3, -6), Row(20, 2, -4) };
                    break;
            }

            CheckRows(statement, 2, values, columns, expected);
        }

        public enum OtherForm
        {
            OrderByTheSecond,
            Rollup,
            FirstWithNamedFilter
        }

        [Test]
        public void LookAlikeAggregationsKeepTheirParametersInOtherForms([Values] OtherForm form)
        {
            var columns = new[] { "N", "a", "b" };
            var values = new object[] { 1, -2 };

            string statement;
            object[][] expected;
            switch (form) {
                case OtherForm.OrderByTheSecond:
                    statement = "select N, sum(M*?::int) as a, sum(M*?::int) as b" + FROM + "group by N order by b desc";
                    expected = new[] { Row(20, 2, -4), Row(10, 3, -6), Row(30, 4, -8) };
                    break;
                case OtherForm.Rollup:
                    statement = "select N, sum(M*?::int) as a, sum(M*?::int) as b" + FROM + "group by rollup(N)";
                    expected = new[] { Row(10, 3, -6), Row(30, 4, -8), Row(20, 2, -4), Row(null, 9, -18) };
                    break;
                default:
                    statement = "select first(N, filter: N>?::int) as a, first(N, filter: N>?::int) as b" + FROM;
                    columns = new[] { "a", "b" };
                    values = new object[] { 1, 20 };
                    expected = new[] { Row(10, 30) };
                    break;
            }

            CheckRows(statement, 2, values, columns, expected);
        }

        public enum Repeat
        {
            InOrderBy,
            InHaving,
            OnlyInHaving,
            OfAnExpressionInGrouping
        }

        [Test]
        public void ARepeatedAggregationInAnotherClauseStillUsesTheSameParameter([Values] Repeat form)
        {
            var columns = new[] { "N", "s" };

            string statement;
            object[][] expected;
            switch (form) {
                case Repeat.InOrderBy:
                    statement = "select N, sum(M*?::int) as s" + FROM + "group by N order by sum(M*?::int) desc";
                    expected = new[] { Row(30, 4), Row(10, 3), Row(20, 2) };
                    break;
                case Repeat.InHaving:
                    statement = "select N, sum(M*?::int) as s" + FROM + "group by N having sum(M*?::int) > 2";
                    expected = new[] { Row(10, 3), Row(30, 4) };
                    break;
                case Repeat.OnlyInHaving:
                    statement = "select N" + FROM + "group by N having sum(M+?::int) > 3 and sum(M+?::int) < 6";
                    columns = new[] { "N" };
                    expected = new[] { Row(10), Row(30) };
                    break;
                default:
                    statement = "select grouping(N+?::int) as g, sum(M) as s" + FROM + "group by rollup(N+?::int)";
                    columns = new[] { "g", "s" };
                    expected = new[] { Row(0, 3), Row(0, 4), Row(0, 2), Row(1, 9) };
                    break;
            }

            CheckRows(statement, 1, new object[] { 1 }, columns, expected);
        }

        private static void CheckRows(
            string statement,
            int parameterCount,
            object[] values,
            string[] columns,
            object[][] expected)
        {
            using (var runtime = new SupportItemRuntime()) {
                // a parameter beyond the expected ones gets the first value; the count is checked below
                runtime.Deploy(
                    "@name('s') " + statement,
                    number => number <= values.Length ? values[number - 1] : values[0],
                    columns);

                Assert.That(runtime.ParameterCount, Is.EqualTo(parameterCount), "substitution parameters listed");

                runtime.Send((10, 1), (10, 2), (30, 4), (20, 2));

                Assert.That(runtime.Rows, Is.EqualTo(expected));
            }
        }

        private static object[] Row(params object[] values)
        {
            return values;
        }
    }
}
