# Arabic and English: Mobile Contract

For the Flutter team. It covers:

1. The account language, which decides the language of notifications, pushes and emails.
2. Room categories with Arabic and English names, now managed by admins.
3. `errorCode`, a stable value to translate errors in the app.
4. What stays in one language, and what the app has to translate itself.

REST responses use the usual envelope `{ statusCode, succeeded, message, data, errors, meta }`.
`statusCode` is the status as text, such as `"OK"` or `"BadRequest"`; only `DEVICE_BLOCKED` and unexpected
500 responses send a number there. Use the HTTP status instead.
Routes start with `/Api/V1` and need the normal bearer token, unless a section says otherwise.

**Nothing was renamed or removed.** Every field, value and message that build `1.0.1+2` reads is
unchanged. All of this is additive, so the app can adopt it one section at a time.

**`Accept-Language` is ignored.** The backend never reads it. The language comes only from the
account (section 1), so send the language explicitly.

---

## 1. Account language

Two languages: `ar` and `en`. Every existing account, and every account created without a language,
is `ar`.

### 1.1 Read and change it

`GET /api/Profile/language` and `PUT /api/Profile/language`. The path is `/api/Profile`, like the other
profile routes, not `/Api/V1`. Both work for **Active, Pending and ReRecord** accounts, so a user who is
still waiting for voice review can already choose a language.

Request (`Content-Type: application/json`):

```json
{ "language": "en" }
```

Response, for both calls:

```json
{
  "statusCode": "OK",
  "succeeded": true,
  "message": "…",
  "data": { "preferredLanguage": "en" }
}
```

- Case and region are ignored: `EN`, `en-US` and `ar_EG` are accepted and stored as `en`, `en`, `ar`.
- The change applies to the next notification, push or email. Nothing already stored is translated again.

| Status | `errorCode` | When |
|---|---|---|
| 400 | `UNSUPPORTED_LANGUAGE` | Any other language, an empty value, or no body. The stored language does not change. |
| 404 | `USER_NOT_FOUND` | The account was deleted, banned or rejected after the token was issued. |

### 1.2 In the profile

`GET /api/Profile/me` and `PUT /api/Profile/update` return `preferredLanguage` in `data`. It is read-only
there: `update` does not change it. The login response does not contain it, so read it from
`me` or `language` after login.

### 1.3 At sign-up

`POST /Authentication/Register` (multipart form) accepts an optional field `PreferredLanguage`.

| Value | Result |
|---|---|
| Missing or blank | `ar` |
| `ar`, `en`, or a regional form of them | Stored |
| Anything else | 400 `UNSUPPORTED_LANGUAGE`, and no account is created |

**Send it at sign-up.** The first email, with the verification code, is sent straight away in that
language.

### 1.4 What the app should do

1. Send `PreferredLanguage` on register.
2. After login, read `preferredLanguage`. If it differs from the language the user chose in the app,
   call `PUT /api/Profile/language`. This matters for existing users: their accounts all start as `ar`, even
   when their app is in English.
3. Call `PUT` again whenever the user changes the language in settings.

---

## 2. What the account language changes

| Channel | Behaviour |
|---|---|
| Stored notifications (`title`, `message`) | Written in the recipient's language when created. Older ones keep the language they were written in. |
| Push `title` and `body` | The recipient's language. |
| Push `data` keys and values | Unchanged. Keep routing on `data.type`. |
| `account_locked` and `account_rejected` pushes | Still data-only, without a title or body. The app shows its own text. |
| Emails (codes, password reset, voice review, account deletion) | The recipient's language, subject included. English emails are left-to-right. |
| SignalR events | Unchanged. Any text in them is still English. |
| Text typed by people (room titles, messages, admin notes, broadcasts) | Sent as written. |
| REST `message` | Unchanged. Do not show it to users; use `errorCode` (section 4). |

---

## 3. Room categories

Categories used to be three fixed values. Admins can now rename them, add new ones and switch them
off. The first three keep their ids:

| `id` | Old `category` value | Starting names |
|---|---|---|
| 1 | `Relationships` | العلاقات / Relationships |
| 2 | `MentalHealth` | الصحة النفسية / Mental Health |
| 3 | `Others` | أخرى / Others |

Admins can rename these three but can never delete them or switch them off.

### 3.1 List them

`GET /Room/Categories` (any Active user) returns the active categories, already in display order:

```json
{
  "data": [
    { "id": 1, "nameAr": "العلاقات", "nameEn": "Relationships", "sortOrder": 1 },
    { "id": 2, "nameAr": "الصحة النفسية", "nameEn": "Mental Health", "sortOrder": 2 },
    { "id": 3, "nameAr": "أخرى", "nameEn": "Others", "sortOrder": 3 }
  ]
}
```

Use this list for the filter chips and the create-room picker. Do not hard-code names or ids.

### 3.2 Fields on rooms

The feed cards, room state, private-room preview (`ByInvite`) and creation suggestions gained three fields:

```json
{
  "category": "Others",
  "categoryName": "Others",
  "categoryId": 7,
  "categoryNameAr": "الدراسة",
  "categoryNameEn": "Study"
}
```

- **Show `categoryNameAr` or `categoryNameEn`**, by the app's language. Compare categories by `categoryId`.
- `category` and `categoryName` are there for older apps. They only ever hold the three old values, and are
  `Others` for every category an admin adds. They do not follow a rename.
- A room keeps showing its category after an admin switches the category off.

### 3.3 Create a room

`POST /Room/Create` (multipart form) accepts a new optional field `CategoryId`.

| Sent | Result |
|---|---|
| `CategoryId` | Used, even when `Category` is sent too. |
| Only `Category` | Works as before. |
| Neither | `Others`. |

An unknown or switched-off `CategoryId` returns 400 `CATEGORY_NOT_AVAILABLE`, and no room is created.
Reload the list from 3.1 and ask the user to choose again.

`GET /Room/CreationSuggestions` never suggests a category that is switched off. Such a suggestion comes back
as `Others`, so its `categoryId` is always accepted by `Create`.

### 3.4 Filter the feed

`GET /Room/Feed` accepts a new optional query parameter `roomCategoryId`.

| Parameter | Meaning |
|---|---|
| `roomCategoryId=7` | Rooms in exactly that category. An unknown id gives an empty list. |
| `categoryId=Others` | The old filter, unchanged. `Others` also includes every category an admin added. |

Use `roomCategoryId`. If both are sent, it wins.

---

## 4. `errorCode`

Error responses carry a new optional string, `errorCode`:

```json
{
  "statusCode": "BadRequest",
  "succeeded": false,
  "message": "Room is full.",
  "errorCode": "ROOM_FULL"
}
```

- Successful responses do not contain the key at all.
- `message` keeps its old text. Translate `errorCode` in the app and never compare `message`.
- **Always handle a missing or unknown code.** Fall back to a general message for the HTTP status. New codes
  can be added at any time.
- Requests that fail validation before they reach a service (400, `application/problem+json`) keep their
  `title` and `errors`, and also carry `errorCode`.

These carry **no** `errorCode`: 401 responses from the token check, 403 responses from the role check, 429
responses from the rate limiter (they have no body), and errors sent through the SignalR hubs.

### 4.1 Account and sign-in

| `errorCode` | Status | Meaning |
|---|---|---|
| `AGE_NOT_ALLOWED` | 400 | The age is outside 18 to 120. |
| `EMAIL_ALREADY_REGISTERED` | 400 | Sign-up with an email that is in use. |
| `PASSWORD_REJECTED` | 400 | The new password breaks a password rule (sign-up, reset, change). |
| `INVALID_CREDENTIALS` | 400 | Wrong email or password, including the current password when changing it. |
| `EMAIL_NOT_CONFIRMED` | 400 | Correct password, but the email is not confirmed. Send the user to the code screen. |
| `ACCOUNT_LOCKED` | 403 | Temporarily locked. `meta.lockoutEnd` says until when at login and token refresh. |
| `ACCOUNT_BANNED` | 400 or 403 | Permanently banned. |
| `ACCOUNT_REJECTED` | 400 or 403 | Voice review rejected the account. |
| `ACCOUNT_NOT_ACTIVE` | 400 or 403 | The account may not do this yet. |
| `INVALID_REFRESH_TOKEN` | 400 | Sign in again. |
| `INVALID_OTP` | 400 | Wrong or expired code. |
| `TOO_MANY_OTP_ATTEMPTS` | 429 | Too many wrong codes. Try again later. |
| `RERECORD_NOT_ALLOWED` | 400 | A new voice sample was sent, but none was requested. |
| `DEVICE_BLOCKED` | 403 | This device is blocked. The body has only `statusCode` (the number 403 here), `message` and `errorCode`. |
| `UNSUPPORTED_LANGUAGE` | 400 | See section 1. |
| `USER_NOT_FOUND` | 404 | See section 1. |

### 4.2 Uploads (voice sample and pictures)

| `errorCode` | Status | Meaning |
|---|---|---|
| `FILE_TOO_LARGE` | 400 | The file is over the size limit. |
| `FILE_TYPE_NOT_SUPPORTED` | 400 | Wrong extension, or the content is not what the extension says. |
| `UPLOAD_FAILED` | 400 | The server could not store the file. The user can try again. |

### 4.3 Rooms

| `errorCode` | Status | Meaning |
|---|---|---|
| `ROOM_NOT_FOUND` | 404 | No such room. |
| `ROOM_NOT_STARTED` | 400 | Scheduled for later. Offer a reminder. |
| `ROOM_ENDED` | 400 | Ended or cancelled. |
| `ROOM_NOT_LIVE` | 400 | The action needs a live room. |
| `ROOM_ALREADY_LIVE` | 400 | The room was already started. |
| `ROOM_FULL` | 400 | No free place. |
| `ROOM_BANNED` | 400 or 403 | The host removed this user. |
| `ROOM_JOIN_DECLINED` | 403 | The host declined the request to join. |
| `ROOM_INVITE_REQUIRED` | 403 | Private room, and the link's token is missing or wrong. |
| `ROOM_HOST_ONLY` | 400 or 403 | Only the host or room staff may do this. |
| `ROOM_NOT_MEMBER` | 400 or 404 | The user is not in the room. |
| `JOIN_REQUEST_NOT_FOUND` | 400, 404 or 409 | No request is waiting. It may already have been handled. |
| `CATEGORY_NOT_AVAILABLE` | 400 | See section 3.3. |

### 4.4 Invites

| `errorCode` | Status | Meaning |
|---|---|---|
| `INVITE_NOT_FOUND` | 404 | Unknown or replaced link. |
| `INVITE_EXPIRED` | 410 | The invite is too old, or its room is over. |
| `INVITE_USED` | 409 or 410 | Someone already used it. |
| `INVITE_REVOKED` | 410 | The host cancelled it. |
| `INVITE_OWN` | 400 | A user opened their own invite. |
| `INVITE_LIMIT_REACHED` | 400 | The user has too many open invites for this room. |
| `INVITE_NOT_AVAILABLE` | 400 | Private rooms use the share link instead. |

### 4.5 General codes

Used when there is nothing more specific to say:

| `errorCode` | Status |
|---|---|
| `VALIDATION_FAILED` | 400 or 422 |
| `BAD_REQUEST` | 400 |
| `UNAUTHORIZED` | 401 |
| `FORBIDDEN` | 403 |
| `NOT_FOUND` | 404 |
| `CONFLICT` | 409 |
| `GONE` | 410 |
| `TOO_MANY_REQUESTS` | 429 |
| `INTERNAL_ERROR` | 500 |

Admin endpoints also use `CATEGORY_NOT_FOUND`, `CATEGORY_NAME_EXISTS`, `CATEGORY_BUILT_IN` and
`CATEGORY_IN_USE`. The app never receives them.

---

## 5. Checklist

1. Send `PreferredLanguage` on register.
2. After login, compare `preferredLanguage` with the app's language, and send it if they differ.
3. Send it again when the user changes the language.
4. Load `GET /Room/Categories` for the filter and the create screen.
5. Show `categoryNameAr` or `categoryNameEn`, compare `categoryId`, and filter with `roomCategoryId`.
6. Send `CategoryId` when creating a room, and handle `CATEGORY_NOT_AVAILABLE`.
7. Translate `errorCode`, with a general message for codes the app does not know.
