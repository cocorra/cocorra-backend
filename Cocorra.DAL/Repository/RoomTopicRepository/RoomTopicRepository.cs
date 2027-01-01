using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomRepository;
using Microsoft.EntityFrameworkCore;

namespace Cocorra.DAL.Repository.RoomTopicRepository;

public class RoomTopicRepository : IRoomTopicRepository
{
    private readonly AppDbContext _dbContext;

    public RoomTopicRepository(AppDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public Task<List<HostedRoomTopicRow>> GetRecentlyHostedAsync(int maxRooms)
    {
        var guests = _dbContext.RoomParticipants.WhoEnteredAsGuests();

        return _dbContext.Rooms
            .AsNoTracking()
            .Where(r => !r.IsPrivate
                     && (r.Status == RoomStatus.Live || r.Status == RoomStatus.Ended)
                     && r.Host!.Status == UserStatus.Active
                     && guests.Any(p => p.RoomId == r.Id))
            .OrderByDescending(r => r.ActualStartedAtUtc ?? r.StartDate)
            .ThenByDescending(r => r.Id)
            .Take(maxRooms)
            .Select(r => new HostedRoomTopicRow(
                r.RoomTitle,
                r.Description,
                r.Category,
                r.CategoryId,
                r.ActualStartedAtUtc ?? r.StartDate))
            .ToListAsync();
    }
}
