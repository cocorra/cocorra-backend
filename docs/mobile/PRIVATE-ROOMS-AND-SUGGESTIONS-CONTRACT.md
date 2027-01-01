# Private Voice Rooms, Waiting Room and Creation Suggestions: Mobile Contract

For the Flutter team. It covers:

1. Private voice rooms that people join through a shareable link (WhatsApp).
2. The host-approval waiting room in front of those rooms.
3. Title and description suggestions on the create-room screen.

All REST responses use the usual envelope `{ statusCode, succeeded, message, data, errors, meta }`.
REST sends enum **names** (`"Live"`, `"Pending"`). Timestamps are UTC ISO-8601 (see
`TIME-HANDLING-CHANGES.md`). Every route below is under `/Api/V1` and needs the normal bearer token.

---

## 0. Behaviour change for `isPrivate` (action needed)

`isPrivate` already existed. It meant "knock and the host approves": any user could tap a private
room in the feed and the host got a join request.

**It now means "link-only".** Only the host and Admins can enter without the link. Anyone else must
send the room's `inviteToken`. Without the token, `POST /Room/{id}/Join` returns **403** and the host
is never notified. That stops feed viewers from spamming the host.

The waiting room still exists, but **behind** the link: see section 4. Private rooms created before
this release keep requiring host approval and get their link the first time the host opens it.

No endpoint, field or SignalR event was renamed or removed. `POST /Room/{roomId}/Approve/{userId}`
still works for the host, but now only for a user who is actually waiting in a Live room. It returns
400 "This user has no pending join request." for anyone else, so it can no longer re-admit a kicked
or declined user.

---

## 1. Creating a private room

`POST /Room/Create` (multipart form, roles Admin, Moderator, Coach). Everything else is unchanged:
duration, cover image, category, scheduled or instant start.

| Form field | Type | Default | Meaning |
|---|---|---|---|
| `isPrivate` | bool | `false` | Link-only room. |
| `showInPublicFeed` | bool | `true` | Private rooms only. `false` hides the room from everyone's feed except its host. Ignored for public rooms. |
| `requireHostApproval` | bool | `true` for private rooms | Private rooms only. Link holders wait until the host admits them. Ignored for public rooms. |

The response is unchanged: `data` is still the new room id. For a private room, **`meta`** carries the
share link, and **only the creator** ever receives it here:

```json
{
  "succeeded": true,
  "data": "3f1c…-room-id",
  "meta": {
    "roomId": "3f1c…-room-id",
    "inviteToken": "Qm9vS2V5LXNhbXBsZS0x",
    "shareUrl": "https://cocorraapp.com/join-room/Qm9vS2V5LXNhbXBsZS0x"
  }
}
```

`meta` is `null` for public rooms.

---

## 2. Share link (host and Admin only)

| Call | Result |
|---|---|
| `GET /Room/{roomId}/ShareLink` | `data: { roomId, inviteToken, shareUrl }` |
| `POST /Room/{roomId}/RegenerateShareLink` | A new token. **The old link stops working immediately.** |

Errors (same for both):

| Status | When |
|---|---|
| 403 | Caller is neither the host nor an Admin. This includes a Moderator or Coach who is not this room's host. |
| 400 | The room is not private. Regenerate also refuses ended or cancelled rooms. |
| 404 | Room not found. |
| 409 | Regenerate: someone else rotated the link at the same moment. Call `GET ShareLink` again. `GET ShareLink` returns 409 only if it could not store a first link for an older room; retry it. |

Rotating the link does **not** remove people already admitted. If someone got in through a leaked
link, the host kicks them.

### Share URL and deep link

`shareUrl` is `{Invites:PublicBaseUrl}/{Invites:PrivateRoomPath}/{inviteToken}`. In production that
is `https://cocorraapp.com/join-room/{inviteToken}`. The token is 22 characters from
`[A-Za-z0-9_-]`. Register `/join-room/*` as an app link and read the last path segment as the token.

Suggested WhatsApp text: `Join "<title>" on Cocorra: <shareUrl>`.

---

## 3. Opening a link and joining

### 3.1 Resolve the link

`GET /Room/ByInvite/{inviteToken}` returns the room card. It contains no participants and does not
echo the token.

```json
{
  "data": {
    "roomId": "…", "title": "Moderator training", "description": "…",
    "category": "Others", "categoryName": "Others",
    "hostId": "…", "hostName": "Sara Nabil", "coverImageUrl": "https://…/Rooms/x.jpg",
    "status": "Live", "scheduledAt": "2026-12-04T18:00:00Z", "durationHours": 2,
    "isPrivate": true, "requireHostApproval": true
  }
}
```

| Status | When |
|---|---|
| 404 | Unknown, malformed or rotated token. Show "This link is no longer valid." |
| 403 | The caller's account is not active. |
| 429 | Rate limited. The endpoint is throttled per IP. |

Use `status` to show "starts at …" (Scheduled) or "this room has ended" (Ended or Cancelled).

### 3.2 Join

Keep the token in memory from the deep link and send it on join:

`POST /Room/{roomId}/Join` with JSON body `{ "inviteToken": "…" }`. The body is optional for public
rooms. Older apps that send no body keep working for public rooms.

`POST /Room/{roomId}/RequestJoin` takes the same body and returns the same results, but answers
**400 for public rooms**, and **429** when the per-IP rate limit is hit. Use it from the deep-link flow
if you want that check. Either endpoint is fine.

Send the body as JSON (`Content-Type: application/json`) or send no body at all. A non-empty body in
any other content type is rejected with 415.

Outcomes:

| Result | Meaning | App action |
|---|---|---|
| 200, `livekitToken` set | Admitted. | Connect to LiveKit, then call `RoomHub.JoinRoom(roomId)` as today. |
| 200, `awaitingHostApproval: true`, `livekitToken: null` | In the waiting room. | Show "Waiting for the host to let you in". Listen for `JoinRequestResolved` (section 4.3) and poll `MyJoinStatus` as a fallback. |
| 403 `"This room is private. Join using the invite link."` | No token or wrong token. | Ask for the link. |
| 403 `"You are banned from this room."` | Kicked earlier. The token does not override this. | Show the message and stop. |
| 403 `"The host declined your request to join this room."` | Rejected earlier. The token does not override this. | Show the message and stop. |
| 403 `"Your account is not active."` | The account is banned or not active. | Show the message and stop. |
| 400 | Not started yet, ended, full, or room not found. | Same handling as today. |

`Join` returns **403** only for these access refusals. Every other failure is still **400**, as before.

### 3.3 Who needs the token

| Caller | Token needed? | Waiting room? |
|---|---|---|
| The room's host | No | No |
| Admin | No | No |
| Was admitted to this room before (Active, or Left after leaving or a dropped connection) | No | No |
| Anyone else, Moderators and Coaches included | **Yes** | Yes, if `requireHostApproval` |
| Kicked or rejected in this room | Refused even with the token | — |

### 3.4 Reconnects

Once admitted, a user never knocks again for that room. A dropped socket marks the user as Left, and
both `RoomHub.JoinRoom(roomId)` and `POST /Join` let them straight back in without the token. This
still works after the link is rotated.

Until a user is admitted, `RoomHub.JoinRoom`, `GET /Room/{id}/Token`, `GET /Room/{id}/State`,
`RaiseHand` and `LowerHand` all refuse them. Waiting users get no audio and are not in the room's
SignalR group.

---

## 4. Waiting room (host-approval)

### 4.1 Host: switch it on or off live

`PUT /Room/{roomId}/HostApproval` with body `{ "requireHostApproval": false }`. Host or Admin only.

`data: { roomId, requireHostApproval, admittedUserIds }`. **Switching approval off admits everyone
who is already waiting.** `admittedUserIds` lists them, and each one receives `JoinRequestResolved`.

`GET /Room/{roomId}/State` now also returns `isPrivate` and `requireHostApproval`, so the host's
in-room screen can show the toggle.

### 4.2 Host: list and decide

| Call | Result |
|---|---|
| `GET /Room/{roomId}/JoinRequests` | `data: [{ userId, name, profilePicture, requestedAt }]`, oldest first. |
| `POST /Room/{roomId}/JoinRequests/{userId}/Respond` with body `{ "approve": true }` | `data: { roomId, userId, status: "Approved" or "Rejected", isPrivate, requireHostApproval }` |
| `POST /Room/{roomId}/JoinRequests/ApproveAll` | `data: { roomId, requireHostApproval, admittedUserIds }` |

These are host or Admin only (403 otherwise) and need a Live room (400 otherwise). `Respond` returns
**409** when that request was already decided, for example by an Admin at the same moment. Refresh the
list when you get 409.

A waiting user holds a seat, so approving never overfills the room. A rejected user cannot knock again
in that room.

### 4.3 SignalR events (RoomHub)

| Event | To | Payload |
|---|---|---|
| `JoinRequestReceived` | Host | `{ roomId, userId, userName, profilePicture, requestedAt }` |
| `JoinRequestResolved` | Waiting user | `{ roomId, approved }` |
| `NewJoinRequest` | Host | Legacy event, still sent. Prefer `JoinRequestReceived`. |
| `RequestApproved` | Waiting user | Legacy event, still sent on approval. Prefer `JoinRequestResolved`. |

The host also receives a push notification, "New Join Request". An approved user receives a push,
"Request Approved".

When `approved` is true, call `POST /Join` again. The token is not needed any more. This returns
the LiveKit credentials. Then call `RoomHub.JoinRoom`.

### 4.4 Waiting user: fallback polling

`GET /Room/{roomId}/MyJoinStatus` returns
`data: { roomId, userId, status, isPrivate, requireHostApproval }`.

| `status` | Meaning |
|---|---|
| `None` | Has not asked yet. |
| `Pending` | Waiting. |
| `Approved` | Admitted. Call `Join`. Also returned for the host. |
| `Rejected` | Declined. Stop. |
| `Kicked` | Kicked. Stop. |

Poll every few seconds only while the waiting screen is open and the hub is disconnected.

---

## 5. Feed and room details

- `GET /Room/Feed` items (`RoomSummaryDto`) gain **`isPrivate`**. Show a lock on private rooms.
  Tapping one without a link gets a 403 from `Join`. Show "This room is private. Join using the
  invite link."
- Private rooms created with `showInPublicFeed: false` are missing from everyone's feed except their
  host's.
- The token and share URL are **never** in the feed, the state, or any list. Only `Create` (for the
  creator) and `ShareLink` / `RegenerateShareLink` (for the host and Admins) return them.

---

## 6. Title and description suggestions

`GET /Room/CreationSuggestions?isPrivate=true|false` (roles Admin, Moderator, Coach). `isPrivate` is
optional. Leave it out to get both kinds.

```json
{
  "data": [
    {
      "title": "Moderator training", "description": "Weekly onboarding call",
      "category": "Others", "categoryName": "Others", "durationHours": 2, "isPrivate": true,
      "firstUsedAt": "2026-10-01T18:00:00Z", "lastUsedAt": "2026-12-01T18:00:00Z",
      "useCount": 6, "isFirstRoom": true
    }
  ]
}
```

- Only the caller's own rooms are used. Another host's titles never appear.
- Rooms are grouped by title, description and `isPrivate`. Case and extra spaces are ignored, so
  "Weekly Sync" and "weekly  sync" are one template. Category and duration come from the most recent
  use.
- The template of the caller's **first** room (within the `isPrivate` filter) has `isFirstRoom: true`
  and always comes first. The rest are newest first. There are at most 10 suggestions.
- Only the caller's 500 most recent rooms, plus that first room, are scanned. `useCount` and
  `firstUsedAt` count only those rooms.
- An empty list means the caller has not created a room yet.

One tap fills title, description, category, duration and the private toggle.
The host can still edit every field.

### Recent titles from every host

`GET /Room/RecentTopics` (roles Admin, Moderator, Coach). No parameters.

```json
{
  "data": [
    {
      "title": "Evening talk", "description": "How was your day?",
      "category": "MentalHealth", "categoryName": "MentalHealth", "categoryId": 2,
      "categoryNameAr": "الصحة النفسية", "categoryNameEn": "Mental Health",
      "lastHostedAt": "2026-12-01T18:00:00Z"
    }
  ]
}
```

- Titles come from public rooms of **all** hosts, newest first, at most 10. A room counts once it has
  gone live and at least one guest got in. Private, scheduled and cancelled rooms never appear, nor do
  rooms whose host's account is no longer active.
- The response never says who hosted the room.
- Spelling variants of one title are merged: case, extra spaces, and Arabic forms such as أ/ا and ة/ه.
  Title, description and category come from the most recent use.
- `description` comes back as the app stored it, including the `[META:DUR=...]` tag the app appends to
  every description. Strip the tag before showing it, as the room feed does; nothing may be left, because
  the host wrote none. It is null only when nothing at all was stored.
- A category that has since been switched off comes back as Others, so the values can always be submitted.
- Titles can be up to 100 characters and descriptions up to 250. Skip or shorten what does not fit the
  app's own limits.
- Only the 300 most recent matching rooms are scanned. An empty list is normal on a new server.

---

## 7. Checklist for Flutter

1. Send `isPrivate`, `showInPublicFeed` and `requireHostApproval` from the create screen. Read
   `meta.shareUrl` from the response and offer "Share on WhatsApp".
2. Add a host-only "Share link" action (`GET ShareLink`) and a "Reset link" action
   (`POST RegenerateShareLink`).
3. Handle the `/join-room/{token}` deep link: call `ByInvite`, show the card, then call `Join` or
   `RequestJoin` with the token.
4. Handle the 403 messages and the `awaitingHostApproval` waiting screen.
5. Host waiting-room UI: the approval toggle, the request list, approve or decline, "Admit all", and
   `JoinRequestReceived`.
6. Show the lock on `isPrivate` feed items.
7. Show suggestion chips on the create screen: recent titles of every host from `RecentTopics`, with a
   "New title" chip first. `CreationSuggestions` covers the caller's own rooms only.
