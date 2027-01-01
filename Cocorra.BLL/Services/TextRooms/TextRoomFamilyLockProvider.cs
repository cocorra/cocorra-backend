using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.DAL.Data;
using Cocorra.DAL.Models;
using Microsoft.EntityFrameworkCore;

namespace Cocorra.BLL.Services.TextRooms
{
    /// <summary>
    /// One gate per overflow family, so capacity checks, overflow spawns and family-wide kicks
    /// are serialized. In-process: correct for the single API instance this deployment runs.
    /// </summary>
    public sealed class TextRoomFamilyLockProvider : IDisposable
    {
        private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();

        public SemaphoreSlim ForFamily(Guid primaryRoomId) =>
            _locks.GetOrAdd(primaryRoomId, static _ => new SemaphoreSlim(1, 1));

        internal int GateCount => _locks.Count;

        internal async Task<(SemaphoreSlim? Gate, TextRoom? Room)> AcquireForRoomAsync(
            AppDbContext db, Guid roomId, CancellationToken ct = default)
        {
            var lookup = await db.TextRooms
                .AsNoTracking()
                .Where(r => r.Id == roomId)
                .Select(r => new { r.Id, r.ParentRoomId })
                .FirstOrDefaultAsync(ct);

            if (lookup is null)
                return (null, null);

            var gate = ForFamily(lookup.ParentRoomId ?? lookup.Id);
            await gate.WaitAsync(ct);
            try
            {
                var room = await db.TextRooms
                    .AsNoTracking()
                    .FirstOrDefaultAsync(r => r.Id == roomId, ct);

                var acquired = gate;
                gate = null;
                return (acquired, room);
            }
            finally
            {
                gate?.Release();
            }
        }

        internal async Task<List<SemaphoreSlim>> AcquireFamiliesAsync(
            IEnumerable<Guid> primaryRoomIds, CancellationToken ct = default)
        {
            var sortedIds = primaryRoomIds.Distinct().OrderBy(id => id).ToList();
            var acquired = new List<SemaphoreSlim>(sortedIds.Count);
            try
            {
                foreach (var primaryId in sortedIds)
                {
                    var gate = ForFamily(primaryId);
                    await gate.WaitAsync(ct);
                    acquired.Add(gate);
                }

                return acquired;
            }
            catch
            {
                ReleaseGates(acquired);
                throw;
            }
        }

        internal static void ReleaseGates(IReadOnlyList<SemaphoreSlim> gates)
        {
            foreach (var gate in gates)
                gate.Release();
        }

        public void Dispose()
        {
            foreach (var gate in _locks.Values)
                gate.Dispose();
            _locks.Clear();
        }
    }
}
