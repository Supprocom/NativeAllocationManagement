using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Tests;

internal static partial class NativeGeneratedScenarios
{
    internal static async Task RunBorrowReturnSchedulesAsync(int seed, int iterations, Action<string> trace)
    {
        SeededRandom random = new(seed);
        NativeLayoutBuilder shape = new(1);
        NativeLayoutField<byte> field = shape.Add<byte>(16);
        NativeLayout layout = shape.Build();
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            NativeMemoryBudget budget = new(16);
            Require(layout.TryReserve(budget, out NativeLayoutReservation? permission, out _), "borrow admission failed");
            NativeLayoutOwner?[] slots = new NativeLayoutOwner?[1];
            slots[0] = NativeLayoutReservation.Activate(ref permission, field, static (writer, target) => writer.Region(target).Fill(41));
            using ManualResetEventSlim entered = new(false);
            using ManualResetEventSlim leave = new(false);
            Task reader = Task.Run(() => slots[0]!.Value.Read(field, (view, target) =>
            {
                entered.Set();
                if (!leave.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Scheduled borrow did not receive exit permission.");
                ReadOnlySpan<byte> span = view.Region(target);
                Require(span[0] == 41 && span[15] == 41, "return invalidated an entered borrow");
                return 0;
            }));
            bool consume = iteration == 0 || iteration > 1 && random.Next(2) == 0;
            trace($"borrow-return seed={seed} iteration={iteration} consume={consume}");
            Exception? verificationFailure = null;
            NativeLayoutOwner observed = slots[0]!.Value;
            try
            {
                if (!entered.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Scheduled borrow did not enter.");
                if (consume)
                {
                    ExpectInvalid(() => NativeLayoutOwner.Move(ref slots[0]));
                    Require(!slots[0].HasValue, "failed entered movement did not consume source");
                }
                else
                {
                    ExpectInvalid(observed.Dispose);
                }
                Require(budget.CaptureStatistics().CommittedBytes == 16, "entered borrow backing returned prematurely");
            }
            catch (InvalidOperationException failure) { verificationFailure = failure; }
            catch (TimeoutException failure) { verificationFailure = failure; }
            finally { leave.Set(); }
            try { await reader.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false); }
            finally
            {
                slots[0]?.Dispose();
            }
            if (verificationFailure is not null) ExceptionDispatchInfo.Capture(verificationFailure).Throw();
            Require(observed.CaptureSnapshot().Reservation.OwnedBackingBytes == 0, "borrow completion return differed");
            Require(budget.CaptureStatistics().CommittedBytes == 0, "borrow completion retained charge");
        }
    }
}
