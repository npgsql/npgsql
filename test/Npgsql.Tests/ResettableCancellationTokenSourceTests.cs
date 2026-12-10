using System;
using System.Threading;
using System.Threading.Tasks;
using Npgsql.Util;
using NUnit.Framework;

namespace Npgsql.Tests;

public class ResettableCancellationTokenSourceTests
{
    [Test]
    public async Task Start_and_user_cancellation_racing_with_dispose_does_not_throw_ObjectDisposedException()
    {
        for (var i = 0; i < 500; i++)
        {
            var rcts = new ResettableCancellationTokenSource(TimeSpan.FromSeconds(5));
            using var userCts = new CancellationTokenSource();
            using var barrier = new Barrier(3);

            var startTask = Task.Run(() =>
            {
                barrier.SignalAndWait();
                _ = rcts.Start(userCts.Token);
            });
            var disposeTask = Task.Run(() =>
            {
                barrier.SignalAndWait();
                rcts.Dispose();
            });
            var cancelTask = Task.Run(() =>
            {
                barrier.SignalAndWait();
                userCts.Cancel();
            });

            await Task.WhenAll(startTask, disposeTask, cancelTask);
        }
    }
}
