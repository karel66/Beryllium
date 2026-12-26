using Beryllium.API;
using Beryllium.Drivers;
using Beryllium.Tests.Doubles;

namespace Beryllium.Tests
{
    public sealed class NullDriverBaseTests
    {
        private const string Jane = "cn=jane,ou=users,o=org";

        private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

        private static DirectoryChangeEvent Change(DirectoryChangeType type = DirectoryChangeType.Add, string dn = Jane) =>
            new("users", type, dn, null, DateTimeOffset.UtcNow, []) { DeliveryId = Guid.NewGuid() };

        [Theory]
        [InlineData(DirectoryChangeType.Add, "OnAdd")]
        [InlineData(DirectoryChangeType.Modify, "OnModify")]
        [InlineData(DirectoryChangeType.Delete, "OnDelete")]
        [InlineData(DirectoryChangeType.ModDn, "OnModDn")]
        [InlineData(DirectoryChangeType.PasswordChange, "OnPasswordChange")]
        [InlineData(DirectoryChangeType.Other, "OnOther")]
        [InlineData((DirectoryChangeType)99, "OnOther")]
        public async Task Each_change_type_calls_its_own_method(DirectoryChangeType type, string method)
        {
            DirectoryChangeEvent change = Change(type);
            ScriptedBaseHandler handler = new((given, source, ct) =>
            {
                Assert.Same(change, given);
                Assert.Equal(Jane, source.Dn);
                Assert.Equal(Cancellation, ct);
                return Task.CompletedTask;
            });

            _ = await handler.HandleAsync(change, Cancellation);

            Assert.Equal([method], handler.Called);
        }

        [Fact]
        public async Task A_handler_that_overrides_or_writes_nothing_returns_null()
        {
            foreach (DirectoryChangeType type in Enum.GetValues<DirectoryChangeType>())
            {
                Assert.Null(await new OverridesNothing().HandleAsync(Change(type), Cancellation));
                Assert.Null(await ScriptedBaseHandler.Runs(static _ => { }).HandleAsync(Change(type), Cancellation));
            }
        }

        [Fact]
        public async Task An_exception_of_the_event_method_reaches_the_service()
        {
            TransientHandlerException busy = new("busy");
            ScriptedBaseHandler handler = ScriptedBaseHandler.Runs(s =>
            {
                s.DeleteObject();
                throw busy;
            });

            Assert.Same(busy, await Assert.ThrowsAsync<TransientHandlerException>(() => handler.HandleAsync(Change(), Cancellation)));
        }

        [Fact]
        public async Task Events_handled_at_once_keep_their_changes_apart()
        {
            TaskCompletionSource bothWrote = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int writing = 0;
            ScriptedBaseHandler handler = new(async (change, source, ct) =>
            {
                _ = source.SetAttribute("title", "a");
                if (Interlocked.Increment(ref writing) == 2)
                {
                    bothWrote.SetResult();
                }
                await bothWrote.Task.WaitAsync(ct);
                source.Entry(change.Dn).DeleteObject();
            });

            HandlerResponse?[] responses = await Task.WhenAll(
                handler.HandleAsync(Change(dn: "cn=a"), Cancellation), handler.HandleAsync(Change(dn: "cn=b"), Cancellation));

            Assert.Equal(["cn=a", "cn=a"], responses[0]!.Records.Select(static r => r.Dn));
            Assert.Equal(["cn=b", "cn=b"], responses[1]!.Records.Select(static r => r.Dn));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_task_that_outlives_the_event_cannot_write(bool eventMethodThrows)
        {
            TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? late = null;
            ScriptedBaseHandler handler = ScriptedBaseHandler.Runs(s =>
            {
                late = WriteLateAsync(s);
                if (eventMethodThrows)
                {
                    throw new TransientHandlerException("busy");
                }
            });
            async Task WriteLateAsync(SourceChanges source)
            {
                await ended.Task;
                source.DeleteObject();
            }

            Exception? thrown = await Record.ExceptionAsync(() => handler.HandleAsync(Change(), Cancellation));
            ended.SetResult();

            Assert.Equal(eventMethodThrows, thrown is TransientHandlerException);
            _ = await Assert.ThrowsAsync<InvalidOperationException>(() => late!.WaitAsync(Cancellation));
        }

        private sealed class OverridesNothing : NullDriverBase
        {
        }
    }
}