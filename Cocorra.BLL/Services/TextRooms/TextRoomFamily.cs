using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.DAL.Data;
using Cocorra.DAL.Models;
using Microsoft.EntityFrameworkCore;

namespace Cocorra.BLL.Services.TextRooms
{
    internal static class TextRoomFamily
    {
        public static Guid PrimaryIdOf(TextRoom room) => room.ParentRoomId ?? room.Id;

        public static Task<bool> IsUserKickedAsync(
            AppDbContext db, Guid primaryRoomId, Guid userId, CancellationToken ct = default) =>
            db.TextRoomParticipants
                .AsNoTracking()
                .AnyAsync(p => p.UserId == userId
                    && p.IsKicked
                    && (p.TextRoomId == primaryRoomId || p.TextRoom!.ParentRoomId == primaryRoomId),
                    ct);

        public static Task<bool> IsAnyUserKickedAsync(
            AppDbContext db, Guid primaryRoomId, Guid firstUserId, Guid secondUserId, CancellationToken ct = default) =>
            firstUserId == secondUserId
                ? IsUserKickedAsync(db, primaryRoomId, firstUserId, ct)
                : db.TextRoomParticipants
                    .AsNoTracking()
                    .AnyAsync(p => (p.UserId == firstUserId || p.UserId == secondUserId)
                        && p.IsKicked
                        && (p.TextRoomId == primaryRoomId || p.TextRoom!.ParentRoomId == primaryRoomId),
                        ct);

        public static Task<List<Guid>> GetRoomIdsAsync(
            AppDbContext db, Guid primaryRoomId, CancellationToken ct = default) =>
            db.TextRooms
                .AsNoTracking()
                .Where(r => r.Id == primaryRoomId || r.ParentRoomId == primaryRoomId)
                .OrderBy(r => r.OverflowIndex)
                .Select(r => r.Id)
                .ToListAsync(ct);
    }
}
