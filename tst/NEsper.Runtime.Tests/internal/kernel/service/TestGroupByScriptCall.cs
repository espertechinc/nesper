///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;

using com.espertech.esper.common.@internal.compile.stage1.spec;
using com.espertech.esper.common.@internal.epl.expression.core;
using com.espertech.esper.common.@internal.epl.expression.visitor;
using com.espertech.esper.common.@internal.epl.script.core;

using NUnit.Framework;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
    /// <summary>
    /// A script call in <c>group by</c> compiles and gives the rows that a plain expression gives.
    /// </summary>
    [TestFixture]
    public class TestGroupByScriptCall
    {
        private const string SCRIPT = "int add2(a,b) [a+b]";
        private const string FROM = " from Item#length_batch(4) ";
        private const string FROM_I = " from Item#length_batch(4) as i ";

        public enum GroupByForm
        {
            Alone,
            BesideAProperty,
            InRollup,
            InGroupByOfAnAggregation,
            WithASubstitutionParameter
        }

        [Test]
        public void StatementThatGroupsByAScriptCallCompilesAndGroups([Values] GroupByForm form)
        {
            string statement;
            string[] columns;
            object[][] expected;
            switch (form) {
                case GroupByForm.Alone:
                    statement = "select add2(N,1) as g, sum(M) as s" + FROM + "group by add2(N,1)";
                    columns = new[] { "g", "s" };
                    expected = new[] { Row(11, 3), Row(31, 4), Row(21, 2) };
                    break;
                case GroupByForm.BesideAProperty:
                    statement = "select add2(N,1) as g, N, sum(M) as s" + FROM + "group by N, add2(N,1)";
                    columns = new[] { "g", "N", "s" };
                    expected = new[] { Row(11, 10, 3), Row(31, 30, 4), Row(21, 20, 2) };
                    break;
                case GroupByForm.InRollup:
                    statement = "select sum(M) as s" + FROM + "group by rollup(add2(N,1))";
                    columns = new[] { "s" };
                    expected = new[] { Row(3), Row(4), Row(2), Row(9) };
                    break;
                case GroupByForm.InGroupByOfAnAggregation:
                    statement = "select N, sum(M, group_by:(add2(N,1))) as s" + FROM;
                    columns = new[] { "N", "s" };
                    expected = new[] { Row(10, 3), Row(10, 3), Row(30, 4), Row(20, 2) };
                    break;
                default:
                    statement = "select add2(N,?::int) as g, sum(M) as s" + FROM + "group by add2(N,?::int)";
                    columns = new[] { "g", "s" };
                    expected = new[] { Row(11, 3), Row(31, 4), Row(21, 2) };
                    break;
            }

            // a stack overflow would end the test run, so the walk is checked before anything is compiled
            CheckWalkOfAScriptCallEnds();

            CheckRows("@name('s') expression " + SCRIPT + " " + statement, columns, expected);
        }

        public enum RollupForm
        {
            ScriptCall,
            PropertyAndScriptCall,
            Having,
            RollupOfTheProperty,
            PrefixInSelect,
            PrefixInSelectAndHaving,
            PrefixInSelectAndGroupBy,
            CoalesceParameter,
            CoalesceParameterRollupOfTheProperty,
            GroupingParameter,
            CaseParameter,
            InsideCoalesce,
            GroupingOfAScriptCall
        }

        public enum Declared
        {
            InTheStatement,
            ByCreateExpression
        }

        [Test]
        public void ScriptCallInSelectAndRollupGivesTheRowsOfAPlainExpression(
            [Values] RollupForm form,
            [Values] Declared declared)
        {
            const string SELECT = "select add2(N,1) as g, sum(M) as s";
            const string SELECT_I = "select add2(i.N,1) as g, sum(M) as s";

            var columns = new[] { "g", "s" };
            var details = new[] { Row(11, 3), Row(31, 4), Row(21, 2) };
            var withTotal = new[] { Row(11, 3), Row(31, 4), Row(21, 2), Row(null, 9) };
            var withTotalOfOne = new[] { Row(11, 3), Row(31, 4), Row(21, 2), Row(1, 9) };

            string statement;
            object[][] expected;
            switch (form) {
                case RollupForm.ScriptCall:
                    statement = SELECT + FROM + "group by rollup(add2(N,1))";
                    expected = withTotal;
                    break;
                case RollupForm.PropertyAndScriptCall:
                    statement = "select N, add2(N,1) as g, sum(M) as s" + FROM + "group by rollup(N, add2(N,1))";
                    columns = new[] { "N", "g", "s" };
                    expected = new[] {
                        Row(10, 11, 3), Row(30, 31, 4), Row(20, 21, 2),
                        Row(null, null, 3), Row(null, null, 4), Row(null, null, 2),
                        Row(null, null, 9)
                    };
                    break;
                case RollupForm.Having:
                    statement = SELECT + FROM + "group by rollup(add2(N,1)) having add2(N,1) is not null";
                    expected = details;
                    break;
                case RollupForm.RollupOfTheProperty:
                    statement = SELECT + FROM + "group by rollup(N)";
                    expected = withTotal;
                    break;
                case RollupForm.PrefixInSelect:
                    statement = SELECT_I + FROM_I + "group by rollup(add2(N,1))";
                    expected = withTotal;
                    break;
                case RollupForm.PrefixInSelectAndHaving:
                    statement = SELECT_I + FROM_I + "group by rollup(add2(N,1)) having add2(i.N,1) is not null";
                    expected = details;
                    break;
                case RollupForm.PrefixInSelectAndGroupBy:
                    statement = SELECT_I + FROM_I + "group by rollup(add2(i.N,1)) having add2(N,1) is not null";
                    expected = details;
                    break;
                case RollupForm.CoalesceParameter:
                    statement = "select add2(coalesce(N,0),1) as g, sum(M) as s" + FROM +
                                "group by rollup(add2(coalesce(N,0),1))";
                    expected = withTotalOfOne;
                    break;
                case RollupForm.CoalesceParameterRollupOfTheProperty:
                    statement = "select add2(coalesce(N,0),1) as g, sum(M) as s" + FROM + "group by rollup(N)";
                    expected = withTotalOfOne;
                    break;
                case RollupForm.GroupingParameter:
                    statement = "select add2(case when grouping(N)=1 then 0 else N end,1) as g, sum(M) as s" +
                                FROM +
                                "group by rollup(N)";
                    expected = withTotalOfOne;
                    break;
                case RollupForm.CaseParameter:
                    statement = "select N, M, add2(case when N is null then 0 else N end,M) as g, sum(M) as s" +
                                FROM +
                                "group by rollup(M,N)";
                    columns = new[] { "N", "M", "g", "s" };
                    expected = new[] {
                        Row(10, 1, 11, 1), Row(10, 2, 12, 2), Row(30, 4, 34, 4), Row(20, 2, 22, 2),
                        Row(null, 1, 1, 1), Row(null, 2, 2, 4), Row(null, 4, 4, 4),
                        Row(null, null, null, 9)
                    };
                    break;
                case RollupForm.InsideCoalesce:
                    statement = "select coalesce(add2(N,1),-1) as g, sum(M) as s" + FROM +
                                "group by rollup(add2(N,1))";
                    expected = new[] { Row(11, 3), Row(31, 4), Row(21, 2), Row(-1, 9) };
                    break;
                default:
                    statement = "select add2(grouping(add2(N,1)),1) as g, sum(M) as s" + FROM +
                                "group by rollup(add2(N,1))";
                    expected = new[] { Row(1, 3), Row(1, 4), Row(1, 2), Row(2, 9) };
                    break;
            }

            string module;
            if (declared == Declared.ByCreateExpression) {
                // without a walk that ends, compiling this form would overflow the stack
                CheckWalkOfAScriptCallEnds();
                module = "create expression " + SCRIPT + ";\n@name('s') " + statement;
            }
            else {
                module = "@name('s') expression " + SCRIPT + " " + statement;
            }

            CheckRows(module, columns, expected);
        }

        private static void CheckRows(
            string module,
            string[] columns,
            object[][] expected)
        {
            using (var runtime = new SupportItemRuntime()) {
                runtime.Deploy(module, _ => 1, columns);
                runtime.Send((10, 1), (10, 2), (30, 4), (20, 2));

                Assert.That(runtime.Rows, Is.EqualTo(expected));
            }
        }

        private static object[] Row(params object[] values)
        {
            return values;
        }

        private static void CheckWalkOfAScriptCallEnds()
        {
            var script = new ExpressionScriptProvided("add2", "a+b", new[] { "a", "b" }, "int", null, null);
            var node = new ScriptCallThatNotesReentry(script);
            node.Accept((ExprNodeVisitorWithParent) new VisitEverything());
        }

        private class ScriptCallThatNotesReentry : ExprNodeScript
        {
            private bool _walking;

            public ScriptCallThatNotesReentry(ExpressionScriptProvided script)
                : base("js", script, new List<ExprNode>())
            {
            }

            public override void Accept(ExprNodeVisitorWithParent visitor)
            {
                if (_walking) {
                    Assert.Fail("the walk of a script call entered the same node again and would not end");
                }

                _walking = true;
                try {
                    base.Accept(visitor);
                }
                finally {
                    _walking = false;
                }
            }
        }

        private class VisitEverything : ExprNodeVisitorWithParent
        {
            public bool IsVisit(ExprNode exprNode) => true;

            public void Visit(
                ExprNode exprNode,
                ExprNode parentExprNode)
            {
            }

            public bool IsWalkDeclExprParam => true;
        }
    }
}
