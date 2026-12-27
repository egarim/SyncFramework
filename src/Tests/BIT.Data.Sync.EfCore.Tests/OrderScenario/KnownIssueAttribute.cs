using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;
using NUnit.Framework.Internal.Commands;
using System;

namespace BIT.Data.Sync.EfCore.Tests.OrderScenario
{
    /// <summary>
    /// Marks a test that describes the wanted behaviour of a problem that is not fixed yet. The test still runs:
    /// while an assertion fails it is reported as skipped, with the issue number and the failure. Once it passes it is
    /// reported as failed, so whoever fixes the issue removes this attribute. An unexpected exception is always a failure.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class KnownIssueAttribute : NUnitAttribute, IWrapTestMethod
    {
        public KnownIssueAttribute(int issue)
        {
            Issue = issue;
        }

        public int Issue { get; }

        public TestCommand Wrap(TestCommand command) => new KnownIssueCommand(command, Issue);

        private sealed class KnownIssueCommand : DelegatingTestCommand
        {
            private readonly int issue;

            public KnownIssueCommand(TestCommand innerCommand, int issue) : base(innerCommand)
            {
                this.issue = issue;
            }

            public override TestResult Execute(TestExecutionContext context)
            {
                try
                {
                    context.CurrentResult = innerCommand.Execute(context);
                }
                catch (Exception ex)
                {
                    context.CurrentResult.RecordException(ex);
                }

                var result = context.CurrentResult;
                if (result.ResultState.Equals(ResultState.Failure))
                    result.SetResult(ResultState.Ignored, $"Known problem, issue #{issue}: {result.Message}");
                else if (result.ResultState.Status == TestStatus.Passed)
                    result.SetResult(ResultState.Failure, $"Issue #{issue} looks fixed: this test passes now. Remove [KnownIssue({issue})] from it.");
                return result;
            }
        }
    }
}
