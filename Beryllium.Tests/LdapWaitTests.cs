using Beryllium.Ldap;

using Microsoft.Extensions.Time.Testing;

using Novell.Directory.Ldap;

namespace Beryllium.Tests
{
    public sealed class LdapWaitTests
    {
        private readonly FakeTimeProvider _time = new();

        [Fact]
        public async Task A_step_that_answers_in_time_returns_its_result()
        {
            int result = await LdapWait.LimitAsync<int>(_ => Task.FromResult(7), TimeSpan.FromSeconds(5), this._time, "late", null,
                TestContext.Current.CancellationToken);

            Assert.Equal(7, result);
        }

        [Fact]
        public async Task A_step_without_an_answer_times_out_as_an_ldap_timeout_and_is_given_up()
        {
            TaskCompletionSource<int> never = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<CancellationToken> started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? givenUp = null;

            Task<int> wait = LdapWait.LimitAsync(ct =>
            {
                started.SetResult(ct);
                return never.Task;
            }, TimeSpan.FromSeconds(5), this._time, "No answer.", step => givenUp = step, TestContext.Current.CancellationToken);
            CancellationToken token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            this._time.Advance(TimeSpan.FromSeconds(5));

            LdapException ex = await Assert.ThrowsAsync<LdapException>(() => wait.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Equal(LdapException.LdapTimeout, ex.ResultCode);
            Assert.Equal("No answer.", ex.LdapErrorMessage);
            Assert.NotNull(givenUp);
            Assert.True(token.IsCancellationRequested);
            never.SetException(new IOException("closed")); // a late failure is observed
        }

        [Fact]
        public async Task Stopping_gives_up_a_step_that_ignores_its_token()
        {
            TaskCompletionSource never = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenSource stop = new();
            bool givenUp = false;

            Task wait = LdapWait.LimitAsync(_ => never.Task, TimeSpan.FromSeconds(5), this._time, "late", _ => givenUp = true, stop.Token);
            await stop.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.True(givenUp);
        }

        [Fact]
        public async Task A_step_that_fails_passes_its_own_error_on()
        {
            LdapException ex = await Assert.ThrowsAsync<LdapException>(() => LdapWait.LimitAsync(
                _ => Task.FromException(new LdapException("gone", LdapException.NoSuchObject, "gone")),
                TimeSpan.FromSeconds(5), this._time, "late", null, TestContext.Current.CancellationToken));

            Assert.Equal(LdapException.NoSuchObject, ex.ResultCode);
        }

        [Fact]
        public async Task An_already_cancelled_token_cancels_the_step_without_touching_a_disposed_source()
        {
            for (int i = 0; i < 20; i++)
            {
                Task? givenUp = null;
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LdapWait.LimitAsync(
                    token =>
                    {
                        token.ThrowIfCancellationRequested();
                        return Task.FromResult(0);
                    },
                    TimeSpan.FromSeconds(5), this._time, "late", step => givenUp = step, new CancellationToken(canceled: true)));

                Assert.NotNull(givenUp);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => givenUp!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            }
        }
    }
}