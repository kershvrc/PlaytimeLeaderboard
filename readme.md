# VRChat Playtime Leaderboard

A VRChat world leaderboard that tracks **total time played** and **times joined** per player, remembers them across sessions with VRChat Persistence, and optionally saves each player's time to a small **Cloudflare Worker** so an all-time board can be shown to everyone.

- **In-world (UdonSharp):** counts time and joins, shows a live leaderboard of the players in the instance.
- **Server (Cloudflare Worker + KV):** stores submitted times and serves them as JSON.
- **Sync flow:** a player presses *Generate Sync Link*, then opens the link or scans the QR code on their phone. The Worker verifies a signature and records the time.
- **Three board modes:** Instance Only, Submitted Only (all-time), and Mixed (live time wins for players currently in the instance).

---

## How it works

```
 Player in VRChat                     Player's phone / browser            Cloudflare
 ----------------                     ------------------------            ----------
 PlayerData (persistence)
   playtimeSeconds, joinCount
        |
 [Generate Sync Link] ---- QR / link ---> GET /sync?u=NAME&t=SECONDS&s=SIG ---> Worker verifies SIG
                                                                                 stores max(old, new) in KV
        |
 VRCStringDownloader  <--------------------------- GET /leaderboard.json <------ top 25 from KV
```

A VRChat world cannot send data to a server directly, which is why the sync step goes through the player's browser.

## Repository layout

```
vrc-playtime-lb/
├─ README.md
├─ LICENSE
├─ worker/
│  ├─ wrangler.jsonc
│  └─ src/index.js
└─ unity/
   ├─ PlaytimeLeaderboard.cs
   └─ Editor/
      └─ PlaytimeLeaderboardUIBuilder.cs
```

## Requirements

- A free [Cloudflare account](https://dash.cloudflare.com/sign-up) with a domain whose DNS is managed by Cloudflare (needed for the custom domain).
- [Node.js](https://nodejs.org/) 18 or newer.
- Unity with the VRChat Worlds SDK (a recent version with **Persistence** support), UdonSharp, and TextMeshPro essentials imported.

---

## Part 1: Cloudflare Worker setup

All commands below run from the `worker/` folder.

### 1. Install Wrangler

```bash
cd worker
npm init -y
npm install -D wrangler
```

### 2. Log in to Cloudflare

```bash
npx wrangler login
```

A browser window opens; approve the access request.

### 3. Create the KV namespace

```bash
npx wrangler kv namespace create PLAYTIME_KV
```

Copy the `id` it prints. You will paste it into the config in the next step.

### 4. Create `wrangler.jsonc`

Replace the placeholders:

```jsonc
{
  "$schema": "./node_modules/wrangler/config-schema.json",
  "name": "vrc-playtime-lb",
  "main": "src/index.js",
  "compatibility_date": "2026-12-09",
  "kv_namespaces": [
    { "binding": "PLAYTIME_KV", "id": "<YOUR_KV_NAMESPACE_ID>" }
  ],
  "routes": [
    { "pattern": "vrc-lb.example.com", "custom_domain": true }
  ]
}
```

- `pattern` is the hostname you want to serve from, for example `vrc-lb.yourdomain.com`. Its parent domain must be on your Cloudflare account.
- Not using a custom domain? Delete the `routes` block and the Worker will be served from `https://vrc-playtime-lb.<your-subdomain>.workers.dev`.

### 5. Add the Worker code

Put the contents of `src/index.js` from this repository in `worker/src/index.js`.

### 6. Generate and set the signing secret

The secret is shared between the Worker and the Unity component. Generate a long random one:

```bash
# macOS / Linux / Git Bash
openssl rand -hex 32
```

```powershell
# PowerShell 7+
[Convert]::ToHexString([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLower()
```

Store it on the Worker (you will be prompted to paste it):

```bash
npx wrangler secret put SIGNING_SECRET
```

Keep a copy of the value; you will paste the same one into Unity in Part 2.

### 7. Deploy

```bash
npx wrangler deploy
```

### 8. Check it works

```bash
curl https://vrc-lb.example.com/leaderboard.json
# -> []

curl "https://vrc-lb.example.com/sync?u=Test&t=100&s=0000000000000000"
# -> Invalid signature.
```

An empty array and an `Invalid signature.` response mean the Worker is live and rejecting unsigned requests.

---

## Part 2: Unity / VRChat setup

### 1. Add the scripts

- `PlaytimeLeaderboard.cs` goes anywhere in `Assets/` (for example `Assets/PlaytimeLeaderboard/`).
- `PlaytimeLeaderboardUIBuilder.cs` must go in a folder named **`Editor`** (for example `Assets/PlaytimeLeaderboard/Editor/`).

Wait for UdonSharp to finish compiling.

### 2. Build the UI prefab

Click **Tools → Playtime Leaderboard → Create Leaderboard UI**. This creates a world-space canvas with the leaderboard, mode button, sync button, URL box, QR code image and status text. Everything is wired to the `PlaytimeLeaderboard` component, and it is saved as `Assets/PlaytimeLeaderboard/PlaytimeLeaderboardUI.prefab`.

### 3. Fill in the component fields

Select the prefab and set these on the `PlaytimeLeaderboard` component:

| Field | Value |
| --- | --- |
| **Leaderboard Url** | `https://vrc-lb.example.com/leaderboard.json` |
| **Sync Base Url** | `https://vrc-lb.example.com/sync` |
| **Signing Secret** | The same secret you set on the Worker |

`Leaderboard Url` is a `VRCUrl` and can only be set in the inspector, not at runtime.

### 4. Enable persistence and upload

Make sure Persistence is enabled for your world in the VRChat SDK, then build and upload as normal.

### 5. Player-side requirement

VRChat only loads text from a short list of trusted domains. Your domain is almost certainly not on it, so players need **Allow Untrusted URLs** turned on (VRChat Settings → Comfort & Safety). Without it, the server data won't load and the board shows only live instance data.

---

## Server API

| Endpoint | Description |
| --- | --- |
| `GET /leaderboard.json` | Top 25 players: `[{ "name": "Player", "seconds": 12345 }, ...]` |
| `GET /sync?u=<name>&t=<seconds>&s=<sig>` | Records a player's total time if the signature is valid. Only ever increases a stored time. |

### Signature

`s` is a 16-character hex digest computed by the Udon client and verified by the Worker. Both sides run the same algorithm over the UTF-8 string `"<name>:<seconds>:<secret>"`. The reference implementation is `udonSig()` in `worker/src/index.js`.

Test vector, useful if you port the verifier to another language:

```
name = "[1] Local Player", seconds = 389, secret = ""  ->  1b57e13f13127e96
```

---

## Security notes

- The signing secret lives inside the uploaded world, so a determined person can extract it. Treat the signature as protection against casual URL editing, not as strong authentication.
- Persisted player data is client-side, so a modified client can claim any time.
- The Worker already refuses to lower a stored time and rejects names containing `<` or `>` (they would be read as rich-text tags by TextMeshPro). Extra server-side limits are worth adding if cheating matters to you, for example capping how fast a player's time can grow between syncs.
- Rotate the secret if it is ever exposed: run `npx wrangler secret put SIGNING_SECRET` with the new value, paste the same one into the Unity component, and re-upload the world.

## Troubleshooting

| Symptom | Likely cause |
| --- | --- |
| `Invalid signature.` | The **Signing Secret** in Unity doesn't match the Worker's `SIGNING_SECRET` (an empty secret in Unity is the most common cause). |
| Board shows no server entries | Player hasn't enabled Allow Untrusted URLs, **Leaderboard Url** isn't set, or the endpoint isn't returning a JSON array. Check the server status text on the prefab. |
| "Your playtime hasn't loaded yet" | Persistence data hasn't restored yet; wait a few seconds and press the button again. |
| QR code won't scan | Keep the QR image square and unscaled, and use a bright screen. If the link is very long the status text says so; copy the link instead. |
| `Invalid name.` | The display name contains `<`, `>` or control characters. |
| Buttons don't respond in VRChat | The canvas needs the VRC UI Shape component and a collider; the prefab builder adds both. |

## License

MIT License

Copyright (c) 2026 kershvrc

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.