using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Cocorra.BLL.Services.TextRooms
{
    public sealed class TextRoomPresenceTracker : ITextRoomPresenceTracker
    {
        // Structural mutations span three indices; synchronizing writes preserves cross-index
        // invariants while GetOnlineCount/IsOnline/GetGlobalOnlineUserCount stay lock-free O(1).
        private readonly Lock _sync = new();
        private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, Dictionary<string, bool>>> _rooms = new();
        private readonly ConcurrentDictionary<string, HashSet<(Guid RoomId, Guid UserId)>> _connections = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<Guid, int> _userRoomCounts = new();

        public TextRoomPresenceAddition AddConnection(Guid roomId, Guid userId, string connectionId, bool isStaff = false)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);

            lock (_sync)
            {
                var roomUsers = _rooms.GetOrAdd(
                    roomId, static _ => new ConcurrentDictionary<Guid, Dictionary<string, bool>>());
                var wentOnline = false;

                if (!roomUsers.TryGetValue(userId, out var userConnections))
                {
                    userConnections = new Dictionary<string, bool>(StringComparer.Ordinal);
                    roomUsers[userId] = userConnections;
                    IncrementUserRoomCount(userId);
                    wentOnline = true;
                }

                var connectionAdded = !userConnections.ContainsKey(connectionId);
                userConnections[connectionId] = isStaff;

                var connectionEntries = _connections.GetOrAdd(connectionId, static _ => new HashSet<(Guid, Guid)>());
                connectionEntries.Add((roomId, userId));

                return new TextRoomPresenceAddition(wentOnline, connectionAdded);
            }
        }

        public IReadOnlyList<TextRoomPresenceChange> RemoveConnection(string connectionId)
        {
            if (string.IsNullOrWhiteSpace(connectionId))
                return Array.Empty<TextRoomPresenceChange>();

            lock (_sync)
            {
                if (!_connections.TryRemove(connectionId, out var entries) || entries.Count == 0)
                    return Array.Empty<TextRoomPresenceChange>();

                var changes = new List<TextRoomPresenceChange>(entries.Count);
                foreach (var (roomId, userId) in entries)
                {
                    var wentOffline = RemoveConnectionFromRoomCore(roomId, userId, connectionId);
                    changes.Add(new TextRoomPresenceChange(roomId, userId, wentOffline));
                }

                return changes;
            }
        }

        public TextRoomPresenceChange? RemoveConnectionFromRoom(Guid roomId, string connectionId)
        {
            if (string.IsNullOrWhiteSpace(connectionId))
                return null;

            lock (_sync)
            {
                if (!_connections.TryGetValue(connectionId, out var entries))
                    return null;

                var matching = entries.FirstOrDefault(e => e.RoomId == roomId);
                if (matching.RoomId == Guid.Empty)
                    return null;

                entries.Remove(matching);
                if (entries.Count == 0)
                    _connections.TryRemove(connectionId, out _);

                var wentOffline = RemoveConnectionFromRoomCore(roomId, matching.UserId, connectionId);
                return new TextRoomPresenceChange(roomId, matching.UserId, wentOffline);
            }
        }

        public IReadOnlyList<string> RemoveUser(Guid roomId, Guid userId)
        {
            lock (_sync)
            {
                if (!_rooms.TryGetValue(roomId, out var roomUsers) || !roomUsers.TryRemove(userId, out var userConnections))
                    return Array.Empty<string>();

                if (roomUsers.IsEmpty)
                    _rooms.TryRemove(roomId, out _);

                DecrementUserRoomCount(userId);

                foreach (var connectionId in userConnections.Keys)
                    RemoveConnectionIndexEntry(roomId, userId, connectionId);

                return userConnections.Keys.ToList();
            }
        }

        public IReadOnlyList<string> RemoveRoom(Guid roomId)
        {
            lock (_sync)
            {
                if (!_rooms.TryRemove(roomId, out var roomUsers) || roomUsers.IsEmpty)
                    return Array.Empty<string>();

                var removedConnectionIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (userId, userConnections) in roomUsers)
                {
                    DecrementUserRoomCount(userId);
                    foreach (var connectionId in userConnections.Keys)
                    {
                        removedConnectionIds.Add(connectionId);
                        RemoveConnectionIndexEntry(roomId, userId, connectionId);
                    }
                }

                return removedConnectionIds.ToList();
            }
        }

        public int GetOnlineCount(Guid roomId) =>
            _rooms.TryGetValue(roomId, out var roomUsers) ? roomUsers.Count : 0;

        public bool IsOnline(Guid roomId, Guid userId) =>
            _rooms.TryGetValue(roomId, out var roomUsers) && roomUsers.ContainsKey(userId);

        public IReadOnlyList<TextRoomOnlineMember> GetRoomMembers(Guid roomId)
        {
            lock (_sync)
            {
                if (!_rooms.TryGetValue(roomId, out var roomUsers) || roomUsers.IsEmpty)
                    return Array.Empty<TextRoomOnlineMember>();

                var members = new List<TextRoomOnlineMember>(roomUsers.Count);
                foreach (var (userId, userConnections) in roomUsers)
                {
                    var connections = new List<TextRoomConnection>(userConnections.Count);
                    foreach (var (connectionId, isStaff) in userConnections)
                        connections.Add(new TextRoomConnection(connectionId, isStaff));

                    members.Add(new TextRoomOnlineMember(userId, connections));
                }

                return members;
            }
        }

        public IReadOnlyList<string> GetNonStaffConnectionsForUsers(
            Guid roomId, IReadOnlyCollection<Guid> userIds, Guid excludedUserId)
        {
            if (userIds.Count == 0)
                return Array.Empty<string>();

            lock (_sync)
            {
                if (!_rooms.TryGetValue(roomId, out var roomUsers) || roomUsers.IsEmpty)
                    return Array.Empty<string>();

                HashSet<string>? connections = null;
                foreach (var userId in userIds)
                {
                    if (userId == excludedUserId || !roomUsers.TryGetValue(userId, out var userConnections))
                        continue;

                    foreach (var (connectionId, isStaff) in userConnections)
                    {
                        if (!isStaff)
                        {
                            connections ??= new HashSet<string>(StringComparer.Ordinal);
                            connections.Add(connectionId);
                        }
                    }
                }

                return connections is null ? Array.Empty<string>() : connections.ToList();
            }
        }

        public IReadOnlyList<string> GetNonStaffConnectionsExceptUser(Guid roomId, Guid excludedUserId)
        {
            lock (_sync)
            {
                if (!_rooms.TryGetValue(roomId, out var roomUsers) || roomUsers.IsEmpty)
                    return Array.Empty<string>();

                var connections = new List<string>();
                foreach (var (userId, userConnections) in roomUsers)
                {
                    if (userId == excludedUserId)
                        continue;

                    foreach (var (connectionId, isStaff) in userConnections)
                    {
                        if (!isStaff)
                            connections.Add(connectionId);
                    }
                }

                return connections;
            }
        }

        public int GetGlobalOnlineUserCount() => _userRoomCounts.Count;

        private bool RemoveConnectionFromRoomCore(Guid roomId, Guid userId, string connectionId)
        {
            if (!_rooms.TryGetValue(roomId, out var roomUsers)
                || !roomUsers.TryGetValue(userId, out var userConnections))
            {
                return false;
            }

            userConnections.Remove(connectionId);
            if (userConnections.Count > 0)
                return false;

            roomUsers.TryRemove(userId, out _);
            if (roomUsers.IsEmpty)
                _rooms.TryRemove(roomId, out _);

            DecrementUserRoomCount(userId);
            return true;
        }

        private void RemoveConnectionIndexEntry(Guid roomId, Guid userId, string connectionId)
        {
            if (!_connections.TryGetValue(connectionId, out var entries))
                return;

            entries.Remove((roomId, userId));
            if (entries.Count == 0)
                _connections.TryRemove(connectionId, out _);
        }

        private void IncrementUserRoomCount(Guid userId)
        {
            _userRoomCounts[userId] = _userRoomCounts.TryGetValue(userId, out var current) ? current + 1 : 1;
        }

        private void DecrementUserRoomCount(Guid userId)
        {
            if (!_userRoomCounts.TryGetValue(userId, out var current))
                return;

            if (current <= 1)
                _userRoomCounts.TryRemove(userId, out _);
            else
                _userRoomCounts[userId] = current - 1;
        }
    }
}
