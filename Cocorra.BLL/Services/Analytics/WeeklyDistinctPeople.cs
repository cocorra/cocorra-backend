using Cocorra.DAL.Data;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.DAL.Time;
using Microsoft.EntityFrameworkCore;

namespace Cocorra.BLL.Services.Analytics;

/// <summary>
/// Different people per Cairo week, keyed by the Saturday it starts on. The daily read model
/// cannot answer this: adding up its daily counts counts someone once for every day she came.
/// </summary>
internal sealed class WeeklyDistinctPeople
{
    private readonly Dictionary<DateOnly, int> _guests;
    private readonly Dictionary<DateOnly, int> _speakers;
    private readonly Dictionary<DateOnly, int> _hosts;

    private WeeklyDistinctPeople(
        Dictionary<DateOnly, int> guests,
        Dictionary<DateOnly, int> speakers,
        Dictionary<DateOnly, int> hosts)
    {
        _guests = guests;
        _speakers = speakers;
        _hosts = hosts;
    }

    public int Guests(DateOnly week) => _guests.GetValueOrDefault(week);
    public int Speakers(DateOnly week) => _speakers.GetValueOrDefault(week);

    /// <summary>Hosts who created a room that week, whether or not it went live (M-200).</summary>
    public int Hosts(DateOnly week) => _hosts.GetValueOrDefault(week);

    /// <summary>Loads the weeks from <paramref name="firstWeek"/> up to, not including, <paramref name="endWeek"/>.</summary>
    public static async Task<WeeklyDistinctPeople> LoadAsync(
        AppDbContext db,
        DateOnly firstWeek,
        DateOnly endWeek,
        CancellationToken cancellationToken)
    {
        var fromUtc = CairoTime.StartOfDayUtc(firstWeek);
        var untilUtc = CairoTime.StartOfDayUtc(endWeek);
        var guests = db.RoomParticipants
            .AsNoTracking()
            .WhoEnteredAsGuests()
            .Where(p => p.JoinedAt >= fromUtc && p.JoinedAt < untilUtc);
        var rooms = db.Rooms
            .AsNoTracking()
            .Where(r => r.CreatedAt >= fromUtc && r.CreatedAt < untilUtc);

        return new WeeklyDistinctPeople(
            await CountAsync(guests.Select(p => new Sighting(p.UserId, p.JoinedAt)), cancellationToken),
            await CountAsync(guests.WhoSpoke().Select(p => new Sighting(p.UserId, p.JoinedAt)), cancellationToken),
            await CountAsync(rooms.Select(r => new Sighting(r.HostId, r.CreatedAt)), cancellationToken));
    }

    private static async Task<Dictionary<DateOnly, int>> CountAsync(
        IQueryable<Sighting> sightings,
        CancellationToken cancellationToken)
    {
        var people = new Dictionary<DateOnly, HashSet<Guid>>();
        await foreach (var (personId, atUtc) in sightings.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            var week = CairoTime.WeekOf(atUtc);
            if (!people.TryGetValue(week, out var seen))
                people[week] = seen = [];
            seen.Add(personId);
        }

        return people.ToDictionary(week => week.Key, week => week.Value.Count);
    }

    private sealed record Sighting(Guid PersonId, DateTime AtUtc);
}
