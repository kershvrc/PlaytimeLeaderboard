using TMPro;
using UdonSharp;
using UnityEngine;
using UnityEngine.UI;
using VRC.SDK3.Data;
using VRC.SDK3.Persistence;
using VRC.SDK3.StringLoading;
using VRC.SDKBase;
using VRC.Udon.Common.Interfaces;

public enum LeaderboardMode
{
    InstanceOnly = 0,
    SubmittedOnly = 1,
    Mixed = 2
}

/// <summary>
/// Tracks total time played and times joined per player using VRChat Persistence (PlayerData),
/// fetches submitted times from an external JSON endpoint, supports Instance / Submitted / Mixed modes,
/// and generates a sync URL + a real, scannable QR code for saving time to the server.
///
/// Server JSON format expected: [ { "name": "Player", "seconds": 12345 }, ... ]
/// </summary>
[UdonBehaviourSyncMode(BehaviourSyncMode.None)]
public class PlaytimeLeaderboard : UdonSharpBehaviour
{
    [Header("UI - Leaderboard")]
    public TextMeshProUGUI boardText;
    public TextMeshProUGUI modeLabelText;

    [Header("UI - Sync URL & QR")]
    public TMP_InputField syncUrlInput;
    public RawImage qrCodeImage;
    public TextMeshProUGUI syncStatusText;

    [Header("UI - Server status (optional, handy for debugging in-world)")]
    public TextMeshProUGUI serverStatusText;

    [Header("External Server")]
    public VRCUrl leaderboardUrl;
    public string syncBaseUrl = "";
    public string signingSecret = "";
    public float externalPollInterval = 60f;

    [Header("Settings")]
    public LeaderboardMode currentMode = LeaderboardMode.Mixed;
    [Tooltip("How many players to show")]
    public int maxRows = 10;
    [Tooltip("How often (seconds) your playtime is written to persistence")]
    public float saveInterval = 30f;
    [Tooltip("How often (seconds) the board is rebuilt")]
    public float refreshInterval = 5f;
    [Tooltip("Max characters of a display name before it's cut off")]
    public int maxNameLength = 18;
    [Tooltip("Colour (hex, no #) used to highlight your own row")]
    public string localHighlightHex = "FFD54A";
    [Tooltip("QR mask pattern 0-7. Only change if a particular URL refuses to scan.")]
    public int qrMask = 0;

    private const string KEY_TIME = "playtimeSeconds";
    private const string KEY_JOINS = "joinCount";
    private const string HEX = "0123456789ABCDEF";

    private bool _restored;
    private float _unsavedSeconds;
    private float _saveTimer;
    private float _refreshTimer;
    private float _pollTimer;
    private bool _refreshNow;
    private float _lastRequestTime = -100f;

    private string[] _subNames = new string[0];
    private int[] _subTimes = new int[0];
    private int _subCount = 0;

    // QR state
    private Texture2D _qrTexture;
    private int _qrTexSize;
    private int _qrSize;
    private bool[] _qrMod;
    private bool[] _qrFn;

    // QR tables for ECC level L, versions 1-9 (index = version - 1)
    private int[] QR_DATA_CW = new int[] { 19, 34, 55, 80, 108, 136, 156, 194, 232 };
    private int[] QR_EC_PER_BLOCK = new int[] { 7, 10, 15, 20, 26, 18, 20, 24, 30 };
    private int[] QR_BLOCKS = new int[] { 1, 1, 1, 1, 1, 2, 2, 2, 2 };

    private void Start()
    {
        if (boardText != null) boardText.text = "Loading playtime...";
        UpdateModeLabel();
        RequestExternalLeaderboard();
    }

    private void OnDestroy()
    {
        if (_qrTexture != null)
        {
            Destroy(_qrTexture);
            _qrTexture = null;
        }
    }

    public override void OnPlayerRestored(VRCPlayerApi player)
    {
        if (!Utilities.IsValid(player)) return;

        if (player.isLocal)
        {
            int joins = 0;
            if (PlayerData.HasKey(player, KEY_JOINS)) joins = PlayerData.GetInt(player, KEY_JOINS);
            PlayerData.SetInt(KEY_JOINS, joins + 1);

            if (!PlayerData.HasKey(player, KEY_TIME)) PlayerData.SetInt(KEY_TIME, 0);

            _unsavedSeconds = 0f;
            _restored = true;
        }

        _refreshNow = true;
    }

    public override void OnPlayerDataUpdated(VRCPlayerApi player, PlayerData.Info[] infos)
    {
        _refreshNow = true;
    }

    public override void OnPlayerLeft(VRCPlayerApi player)
    {
        _refreshNow = true;
    }

    private void Update()
    {
        float dt = Time.unscaledDeltaTime;

        if (_restored)
        {
            _unsavedSeconds += dt;
            _saveTimer += dt;

            if (_saveTimer >= saveInterval)
            {
                _saveTimer = 0f;
                SaveTime();
            }
        }

        _pollTimer += dt;
        if (_pollTimer >= externalPollInterval)
        {
            _pollTimer = 0f;
            RequestExternalLeaderboard();
        }

        _refreshTimer += dt;
        if (_refreshNow || _refreshTimer >= refreshInterval)
        {
            _refreshNow = false;
            _refreshTimer = 0f;
            RebuildBoard();
        }
    }

    public void SetModeInstanceOnly()
    {
        currentMode = LeaderboardMode.InstanceOnly;
        UpdateModeLabel();
        _refreshNow = true;
    }

    public void SetModeSubmittedOnly()
    {
        currentMode = LeaderboardMode.SubmittedOnly;
        UpdateModeLabel();
        RequestExternalLeaderboard();
        _refreshNow = true;
    }

    public void SetModeMixed()
    {
        currentMode = LeaderboardMode.Mixed;
        UpdateModeLabel();
        RequestExternalLeaderboard();
        _refreshNow = true;
    }

    public void CycleMode()
    {
        int next = ((int)currentMode + 1) % 3;
        currentMode = (LeaderboardMode)next;
        UpdateModeLabel();
        if (currentMode != LeaderboardMode.InstanceOnly) RequestExternalLeaderboard();
        _refreshNow = true;
    }

    private void UpdateModeLabel()
    {
        if (modeLabelText == null) return;
        if (currentMode == LeaderboardMode.InstanceOnly) modeLabelText.text = "Mode: Instance Only";
        else if (currentMode == LeaderboardMode.SubmittedOnly) modeLabelText.text = "Mode: Submitted Only";
        else modeLabelText.text = "Mode: Mixed (Live Priority)";
    }

    private void SetServerStatus(string msg)
    {
        if (serverStatusText != null) serverStatusText.text = msg;
    }

    // ---------------------------------------------------------------- external leaderboard

    public void RequestExternalLeaderboard()
    {
        if (leaderboardUrl == null || string.IsNullOrEmpty(leaderboardUrl.Get()))
        {
            SetServerStatus("Server: no leaderboard URL set");
            return;
        }

        // VRChat rate-limits string loading to roughly one request per 5 seconds.
        if (Time.unscaledTime - _lastRequestTime < 5.5f) return;
        _lastRequestTime = Time.unscaledTime;

        SetServerStatus("Server: loading...");
        VRCStringDownloader.LoadUrl(leaderboardUrl, (IUdonEventReceiver)this);
    }

    public override void OnStringLoadSuccess(IVRCStringDownload result)
    {
        if (result == null || string.IsNullOrEmpty(result.Result))
        {
            SetServerStatus("Server: empty response");
            return;
        }

        DataToken token;
        if (!VRCJson.TryDeserializeFromJson(result.Result, out token) || token.TokenType != TokenType.DataList)
        {
            SetServerStatus("Server: response is not a JSON array");
            return;
        }

        DataList list = token.DataList;
        int len = list.Count;
        string[] names = new string[len];
        int[] secs = new int[len];
        int valid = 0;

        for (int i = 0; i < len; i++)
        {
            DataToken itemToken = list[i];
            if (itemToken.TokenType != TokenType.DataDictionary) continue;

            DataDictionary dict = itemToken.DataDictionary;
            DataToken nameToken;
            DataToken secToken;

            if (!dict.TryGetValue("name", out nameToken) || nameToken.TokenType != TokenType.String) continue;
            if (!dict.TryGetValue("seconds", out secToken)) continue;

            int s = 0;
            if (secToken.TokenType == TokenType.Double) s = Mathf.FloorToInt((float)secToken.Double);
            else if (secToken.TokenType == TokenType.Int) s = (int)secToken.Int;
            else continue;

            string n = nameToken.String;
            if (string.IsNullOrEmpty(n)) continue;

            names[valid] = n;
            secs[valid] = s;
            valid++;
        }

        _subNames = names;
        _subTimes = secs;
        _subCount = valid;
        _refreshNow = true;
        SetServerStatus("Server: loaded " + valid + " entries");
    }

    public override void OnStringLoadError(IVRCStringDownload result)
    {
        if (result != null)
        {
            Debug.LogWarning("[PlaytimeLeaderboard] String load error: " + result.ErrorCode + " " + result.Error);
            SetServerStatus("Server error " + result.ErrorCode + ": " + result.Error);
        }
        else
        {
            SetServerStatus("Server: load failed");
        }
    }

    // ---------------------------------------------------------------- sync URL + QR

    // Call from your "Generate / Sync Time" UI button.
    public void GenerateSyncUrl()
    {
        VRCPlayerApi local = Networking.LocalPlayer;
        if (!Utilities.IsValid(local)) return;

        // An empty secret produces a signature the server will always reject.
        if (string.IsNullOrEmpty(signingSecret))
        {
            if (syncStatusText != null) syncStatusText.text = "Signing secret not set - fill it in on the PlaytimeLeaderboard component";
            return;
        }

        // Never sync before persistence has loaded, or we'd submit 0 seconds.
        if (!_restored)
        {
            if (syncStatusText != null) syncStatusText.text = "Your playtime hasn't loaded yet - try again in a moment";
            return;
        }

        int totalSeconds = GetLocalLiveSeconds(local);
        string playerName = local.displayName;
        string sig = ComputeSyncSig(playerName, totalSeconds);

        string url = syncBaseUrl
            + "?u=" + UrlEncodeUtf8(playerName)
            + "&t=" + totalSeconds
            + "&s=" + sig;

        if (syncUrlInput != null)
        {
            syncUrlInput.text = url;
        }

        bool qrOk = RenderQrTexture(url);

        if (syncStatusText != null)
        {
            if (qrOk) syncStatusText.text = "Ready (" + FormatTime(totalSeconds) + ") - Copy link or scan QR";
            else syncStatusText.text = "Link is too long for a QR code (" + url.Length + " chars) - copy the link instead";
        }
    }

    private int GetLocalLiveSeconds(VRCPlayerApi local)
    {
        int baseTime = 0;
        if (Utilities.IsValid(local) && PlayerData.HasKey(local, KEY_TIME))
        {
            baseTime = PlayerData.GetInt(local, KEY_TIME);
        }
        if (_restored)
        {
            baseTime += Mathf.FloorToInt(_unsavedSeconds);
        }
        return baseTime;
    }

    private void SaveTime()
    {
        VRCPlayerApi local = Networking.LocalPlayer;
        if (!Utilities.IsValid(local)) return;

        int whole = Mathf.FloorToInt(_unsavedSeconds);
        if (whole <= 0) return;

        int total = 0;
        if (PlayerData.HasKey(local, KEY_TIME)) total = PlayerData.GetInt(local, KEY_TIME);

        PlayerData.SetInt(KEY_TIME, total + whole);
        _unsavedSeconds -= whole;
    }

    // ---------------------------------------------------------------- board

    private void RebuildBoard()
    {
        if (boardText == null) return;

        int playerCount = VRCPlayerApi.GetPlayerCount();
        VRCPlayerApi[] players = new VRCPlayerApi[playerCount];
        VRCPlayerApi.GetPlayers(players);

        // Build live instance list first (players with restored playtime data).
        string[] instNames = new string[playerCount];
        int[] instTimes = new int[playerCount];
        int[] instJoins = new int[playerCount];
        bool[] instIsLocal = new bool[playerCount];
        int instN = 0;

        for (int i = 0; i < playerCount; i++)
        {
            VRCPlayerApi p = players[i];
            if (!Utilities.IsValid(p)) continue;
            if (!PlayerData.HasKey(p, KEY_TIME)) continue;

            int t = PlayerData.GetInt(p, KEY_TIME);
            if (p.isLocal) t += Mathf.FloorToInt(_unsavedSeconds);

            int j = 0;
            if (PlayerData.HasKey(p, KEY_JOINS)) j = PlayerData.GetInt(p, KEY_JOINS);

            instNames[instN] = p.displayName;
            instTimes[instN] = t;
            instJoins[instN] = j;
            instIsLocal[instN] = p.isLocal;
            instN++;
        }

        int capacity = instN + _subCount;
        string[] rowNames = new string[capacity];
        int[] rowTimes = new int[capacity];
        int[] rowJoins = new int[capacity];
        bool[] rowIsLocal = new bool[capacity];
        bool[] rowIsLive = new bool[capacity];
        int n = 0;

        if (currentMode == LeaderboardMode.InstanceOnly)
        {
            for (int i = 0; i < instN; i++)
            {
                rowNames[n] = instNames[i];
                rowTimes[n] = instTimes[i];
                rowJoins[n] = instJoins[i];
                rowIsLocal[n] = instIsLocal[i];
                rowIsLive[n] = true;
                n++;
            }
        }
        else if (currentMode == LeaderboardMode.SubmittedOnly)
        {
            string localName = Utilities.IsValid(Networking.LocalPlayer) ? Networking.LocalPlayer.displayName : "";
            for (int i = 0; i < _subCount; i++)
            {
                rowNames[n] = _subNames[i];
                rowTimes[n] = _subTimes[i];
                rowJoins[n] = -1;
                rowIsLocal[n] = (!string.IsNullOrEmpty(localName) && _subNames[i] == localName);
                rowIsLive[n] = false;
                n++;
            }
        }
        else // LeaderboardMode.Mixed: live time wins whenever the player is in the instance
        {
            for (int i = 0; i < instN; i++)
            {
                rowNames[n] = instNames[i];
                rowTimes[n] = instTimes[i];
                rowJoins[n] = instJoins[i];
                rowIsLocal[n] = instIsLocal[i];
                rowIsLive[n] = true;
                n++;
            }

            for (int i = 0; i < _subCount; i++)
            {
                string subName = _subNames[i];
                bool alreadyInInstance = false;
                for (int k = 0; k < instN; k++)
                {
                    if (instNames[k] == subName)
                    {
                        alreadyInInstance = true;
                        break;
                    }
                }

                // Skip submitted entry if the player is currently in the instance (use live time instead).
                if (alreadyInInstance) continue;

                rowNames[n] = subName;
                rowTimes[n] = _subTimes[i];
                rowJoins[n] = -1;
                rowIsLocal[n] = false;
                rowIsLive[n] = false;
                n++;
            }
        }

        // Selection sort descending by time.
        for (int i = 0; i < n - 1; i++)
        {
            int best = i;
            for (int k = i + 1; k < n; k++)
            {
                if (rowTimes[k] > rowTimes[best]) best = k;
            }
            if (best != i)
            {
                string sn = rowNames[i]; rowNames[i] = rowNames[best]; rowNames[best] = sn;
                int st = rowTimes[i]; rowTimes[i] = rowTimes[best]; rowTimes[best] = st;
                int sj = rowJoins[i]; rowJoins[i] = rowJoins[best]; rowJoins[best] = sj;
                bool sl = rowIsLocal[i]; rowIsLocal[i] = rowIsLocal[best]; rowIsLocal[best] = sl;
                bool sv = rowIsLive[i]; rowIsLive[i] = rowIsLive[best]; rowIsLive[best] = sv;
            }
        }

        string headerTitle = "<b>TIME PLAYED</b>";
        if (currentMode == LeaderboardMode.InstanceOnly) headerTitle = "<b>TIME PLAYED (INSTANCE)</b>";
        else if (currentMode == LeaderboardMode.SubmittedOnly) headerTitle = "<b>TIME PLAYED (ALL-TIME)</b>";
        else headerTitle = "<b>TIME PLAYED (MIXED)</b>";

        string col3Header = (currentMode == LeaderboardMode.SubmittedOnly) ? "Source" : "Joins";
        string result = headerTitle + "\n";
        result += "<size=70%><alpha=#99>#<pos=10%>Player<pos=62%>Time<pos=84%>" + col3Header + "</size><alpha=#FF>\n";

        int rows = Mathf.Min(n, maxRows);
        for (int i = 0; i < rows; i++)
        {
            string display = rowNames[i];
            if (display.Length > maxNameLength) display = display.Substring(0, maxNameLength - 1) + "…";

            string col3Value;
            if (currentMode == LeaderboardMode.SubmittedOnly)
            {
                col3Value = "Saved";
            }
            else if (currentMode == LeaderboardMode.Mixed && !rowIsLive[i])
            {
                col3Value = "Saved";
            }
            else
            {
                col3Value = rowJoins[i] >= 0 ? rowJoins[i].ToString() : "Live";
            }

            string line = (i + 1) + "<pos=10%>" + display + "<pos=62%>" + FormatTime(rowTimes[i]) + "<pos=84%>" + col3Value;

            if (rowIsLocal[i]) line = "<color=#" + localHighlightHex + ">" + line + "</color>";
            result += line + "\n";
        }

        if (n == 0) result += "No data yet...";

        boardText.text = result;
    }

    private string FormatTime(int totalSeconds)
    {
        int hours = totalSeconds / 3600;
        int minutes = (totalSeconds % 3600) / 60;
        if (hours > 0) return hours + "h " + minutes.ToString("00") + "m";
        return minutes + "m " + (totalSeconds % 60).ToString("00") + "s";
    }

    // ---------------------------------------------------------------- text helpers

    // Manual UTF-8 encoder (returns byte values as ints), so we don't depend on System.Text.Encoding being exposed.
    private int[] Utf8Bytes(string s)
    {
        if (string.IsNullOrEmpty(s)) return new int[0];

        int[] tmp = new int[s.Length * 4];
        int n = 0;

        for (int i = 0; i < s.Length; i++)
        {
            int c = (int)s[i];

            // Combine surrogate pairs into one code point.
            if (c >= 0xD800 && c <= 0xDBFF && i + 1 < s.Length)
            {
                int lo = (int)s[i + 1];
                if (lo >= 0xDC00 && lo <= 0xDFFF)
                {
                    c = 0x10000 + ((c - 0xD800) << 10) + (lo - 0xDC00);
                    i++;
                }
            }

            if (c < 0x80)
            {
                tmp[n] = c; n++;
            }
            else if (c < 0x800)
            {
                tmp[n] = 0xC0 | (c >> 6); n++;
                tmp[n] = 0x80 | (c & 0x3F); n++;
            }
            else if (c < 0x10000)
            {
                tmp[n] = 0xE0 | (c >> 12); n++;
                tmp[n] = 0x80 | ((c >> 6) & 0x3F); n++;
                tmp[n] = 0x80 | (c & 0x3F); n++;
            }
            else
            {
                tmp[n] = 0xF0 | (c >> 18); n++;
                tmp[n] = 0x80 | ((c >> 12) & 0x3F); n++;
                tmp[n] = 0x80 | ((c >> 6) & 0x3F); n++;
                tmp[n] = 0x80 | (c & 0x3F); n++;
            }
        }

        int[] result = new int[n];
        for (int i = 0; i < n; i++) result[i] = tmp[i];
        return result;
    }

    private string UrlEncodeUtf8(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        int[] bytes = Utf8Bytes(value);
        string result = "";

        for (int i = 0; i < bytes.Length; i++)
        {
            int b = bytes[i];
            bool unreserved =
                (b >= 48 && b <= 57) ||   // 0-9
                (b >= 65 && b <= 90) ||   // A-Z
                (b >= 97 && b <= 122) ||  // a-z
                b == 45 || b == 46 || b == 95 || b == 126; // - . _ ~

            if (unreserved)
            {
                result += ((char)b).ToString();
            }
            else
            {
                result += "%" + HEX.Substring(b >> 4, 1) + HEX.Substring(b & 15, 1);
            }
        }
        return result;
    }

    // Deterministic UdonSharp-safe 16-hex digest over name:seconds:secret.
    // NOTE: unchanged algorithm, your server must implement the exact same thing.
    private string ComputeSyncSig(string playerName, int seconds)
    {
        string payload = playerName + ":" + seconds + ":" + signingSecret;
        int[] data = Utf8Bytes(payload);

        ulong h0 = 14695981039346656037UL;
        ulong h1 = 1099511628211UL ^ (ulong)(seconds * 2654435761L);

        for (int i = 0; i < data.Length; i++)
        {
            ulong b = (ulong)data[i];
            h0 ^= b;
            h0 *= 1099511628211UL;
            h1 = ((h1 << 7) | (h1 >> 57)) ^ (b + (ulong)i * 131UL);
            h1 *= 14695981039346656037UL;
        }

        return h0.ToString("x16").Substring(0, 8) + h1.ToString("x16").Substring(0, 8);
    }

    // ================================================================ QR code encoder
    // Real QR: byte mode, error-correction level L, versions 1-9 (up to 230 bytes), Reed-Solomon ECC,
    // proper function patterns, format/version info and masking. Based on the standard algorithm.

    private bool RenderQrTexture(string content)
    {
        if (qrCodeImage == null) return true;
        if (!BuildQr(content)) return false;

        int size = _qrSize;
        int quiet = 4; // quiet zone (white border) scanners require
        int tex = size + quiet * 2;

        if (_qrTexture == null || _qrTexSize != tex)
        {
            if (_qrTexture != null) Destroy(_qrTexture);
            _qrTexture = new Texture2D(tex, tex, TextureFormat.RGBA32, false);
            _qrTexture.filterMode = FilterMode.Point;
            _qrTexture.wrapMode = TextureWrapMode.Clamp;
            _qrTexSize = tex;
            qrCodeImage.texture = _qrTexture;
        }

        Color32 white = new Color32(255, 255, 255, 255);
        Color32 black = new Color32(0, 0, 0, 255);
        Color32[] px = new Color32[tex * tex];
        for (int i = 0; i < px.Length; i++) px[i] = white;

        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c < size; c++)
            {
                if (_qrMod[r * size + c])
                {
                    // Texture row 0 is the bottom, QR row 0 is the top.
                    px[(tex - 1 - (r + quiet)) * tex + (c + quiet)] = black;
                }
            }
        }

        _qrTexture.SetPixels32(px);
        _qrTexture.Apply();
        return true;
    }

    // Builds the module matrix into _qrMod/_qrSize. Returns false if content doesn't fit in version 9.
    private bool BuildQr(string content)
    {
        int[] bytes = Utf8Bytes(string.IsNullOrEmpty(content) ? " " : content);
        int len = bytes.Length;

        int ver = 0;
        for (int v = 1; v <= 9; v++)
        {
            if (len <= QR_DATA_CW[v - 1] - 2)
            {
                ver = v;
                break;
            }
        }
        if (ver == 0) return false;

        int dataCw = QR_DATA_CW[ver - 1];
        int ecLen = QR_EC_PER_BLOCK[ver - 1];
        int blocks = QR_BLOCKS[ver - 1];

        // ---- data codewords: mode (0100), length (8 bits), bytes, terminator, padding
        int[] data = new int[dataCw];
        int bitPos = 0;
        bitPos = AppendBits(data, bitPos, 4, 4);
        bitPos = AppendBits(data, bitPos, len, 8);
        for (int i = 0; i < len; i++) bitPos = AppendBits(data, bitPos, bytes[i], 8);

        int totalBits = dataCw * 8;
        int term = Mathf.Min(4, totalBits - bitPos);
        bitPos += term;
        bitPos = ((bitPos + 7) / 8) * 8;

        int padByte = 0xEC;
        for (int i = bitPos / 8; i < dataCw; i++)
        {
            data[i] = padByte;
            padByte = (padByte == 0xEC) ? 0x11 : 0xEC;
        }

        // ---- Reed-Solomon error correction per block (all blocks are equal length for v1-9, ECC L)
        int blockDataLen = dataCw / blocks;
        int[] divisor = RsDivisor(ecLen);
        int[] ecc = new int[blocks * ecLen];

        for (int b = 0; b < blocks; b++)
        {
            int[] rem = new int[ecLen];
            for (int i = 0; i < blockDataLen; i++)
            {
                int factor = data[b * blockDataLen + i] ^ rem[0];
                for (int k = 0; k < ecLen - 1; k++) rem[k] = rem[k + 1];
                rem[ecLen - 1] = 0;
                for (int k = 0; k < ecLen; k++) rem[k] = rem[k] ^ GfMul(divisor[k], factor);
            }
            for (int k = 0; k < ecLen; k++) ecc[b * ecLen + k] = rem[k];
        }

        // ---- interleave
        int total = dataCw + blocks * ecLen;
        int[] all = new int[total];
        int idx = 0;
        for (int i = 0; i < blockDataLen; i++)
        {
            for (int j = 0; j < blocks; j++)
            {
                all[idx] = data[j * blockDataLen + i];
                idx++;
            }
        }
        for (int i = 0; i < ecLen; i++)
        {
            for (int j = 0; j < blocks; j++)
            {
                all[idx] = ecc[j * ecLen + i];
                idx++;
            }
        }

        // ---- draw
        int size = ver * 4 + 17;
        _qrSize = size;
        _qrMod = new bool[size * size];
        _qrFn = new bool[size * size];

        DrawFunctionPatterns(ver);
        DrawCodewords(all);

        int mask = Mathf.Clamp(qrMask, 0, 7);
        ApplyMask(mask);
        DrawFormatBits(mask);
        return true;
    }

    private int AppendBits(int[] buf, int pos, int value, int count)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            if (((value >> i) & 1) == 1)
            {
                int bi = pos >> 3;
                buf[bi] = buf[bi] | (0x80 >> (pos & 7));
            }
            pos++;
        }
        return pos;
    }

    private int GfMul(int x, int y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z = z ^ (((y >> i) & 1) * x);
        }
        return z;
    }

    private int[] RsDivisor(int degree)
    {
        int[] result = new int[degree];
        result[degree - 1] = 1;
        int root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                result[j] = GfMul(result[j], root);
                if (j + 1 < degree) result[j] = result[j] ^ result[j + 1];
            }
            root = GfMul(root, 2);
        }
        return result;
    }

    private void SetFn(int x, int y, bool dark)
    {
        if (x < 0 || y < 0 || x >= _qrSize || y >= _qrSize) return;
        _qrMod[y * _qrSize + x] = dark;
        _qrFn[y * _qrSize + x] = true;
    }

    private void DrawFunctionPatterns(int ver)
    {
        int size = _qrSize;

        // timing patterns
        for (int i = 0; i < size; i++)
        {
            SetFn(6, i, i % 2 == 0);
            SetFn(i, 6, i % 2 == 0);
        }

        // finder patterns (with separators)
        DrawFinder(3, 3);
        DrawFinder(size - 4, 3);
        DrawFinder(3, size - 4);

        // alignment patterns
        if (ver >= 2)
        {
            int numAlign = ver / 7 + 2;
            int step = (ver * 4 + numAlign * 2 + 1) / (numAlign * 2 - 2) * 2;
            int[] pos = new int[numAlign];
            pos[0] = 6;
            int p = size - 7;
            int ai = numAlign - 1;
            while (ai >= 1)
            {
                pos[ai] = p;
                ai--;
                p -= step;
            }

            for (int i = 0; i < numAlign; i++)
            {
                for (int j = 0; j < numAlign; j++)
                {
                    if ((i == 0 && j == 0) || (i == 0 && j == numAlign - 1) || (i == numAlign - 1 && j == 0)) continue;
                    DrawAlignment(pos[i], pos[j]);
                }
            }
        }

        // reserve format + version areas
        DrawFormatBits(0);
        DrawVersion(ver);
    }

    private void DrawFinder(int cx, int cy)
    {
        for (int dy = -4; dy <= 4; dy++)
        {
            for (int dx = -4; dx <= 4; dx++)
            {
                int dist = Mathf.Max(Mathf.Abs(dx), Mathf.Abs(dy));
                SetFn(cx + dx, cy + dy, dist != 2 && dist != 4);
            }
        }
    }

    private void DrawAlignment(int cx, int cy)
    {
        for (int dy = -2; dy <= 2; dy++)
        {
            for (int dx = -2; dx <= 2; dx++)
            {
                SetFn(cx + dx, cy + dy, Mathf.Max(Mathf.Abs(dx), Mathf.Abs(dy)) != 1);
            }
        }
    }

    private void DrawFormatBits(int mask)
    {
        int size = _qrSize;

        // ECC level L has format bits 01
        int fdata = (1 << 3) | mask;
        int rem = fdata;
        for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        int bits = ((fdata << 10) | rem) ^ 0x5412;

        // first copy
        for (int i = 0; i <= 5; i++) SetFn(8, i, ((bits >> i) & 1) != 0);
        SetFn(8, 7, ((bits >> 6) & 1) != 0);
        SetFn(8, 8, ((bits >> 7) & 1) != 0);
        SetFn(7, 8, ((bits >> 8) & 1) != 0);
        for (int i = 9; i < 15; i++) SetFn(14 - i, 8, ((bits >> i) & 1) != 0);

        // second copy
        for (int i = 0; i < 8; i++) SetFn(size - 1 - i, 8, ((bits >> i) & 1) != 0);
        for (int i = 8; i < 15; i++) SetFn(8, size - 15 + i, ((bits >> i) & 1) != 0);
        SetFn(8, size - 8, true); // always dark
    }

    private void DrawVersion(int ver)
    {
        if (ver < 7) return;
        int size = _qrSize;

        int rem = ver;
        for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
        int bits = (ver << 12) | rem;

        for (int i = 0; i < 18; i++)
        {
            bool bit = ((bits >> i) & 1) != 0;
            int a = size - 11 + i % 3;
            int b = i / 3;
            SetFn(a, b, bit);
            SetFn(b, a, bit);
        }
    }

    private void DrawCodewords(int[] all)
    {
        int size = _qrSize;
        int i = 0;
        int totalBits = all.Length * 8;

        int right = size - 1;
        while (right >= 1)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < size; vert++)
            {
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    bool upward = ((right + 1) & 2) == 0;
                    int y = upward ? size - 1 - vert : vert;
                    int mi = y * size + x;
                    if (!_qrFn[mi] && i < totalBits)
                    {
                        _qrMod[mi] = ((all[i >> 3] >> (7 - (i & 7))) & 1) != 0;
                        i++;
                    }
                }
            }
            right -= 2;
        }
    }

    private void ApplyMask(int mask)
    {
        int size = _qrSize;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int mi = y * size + x;
                if (_qrFn[mi]) continue;

                bool invert = false;
                if (mask == 0) invert = (x + y) % 2 == 0;
                else if (mask == 1) invert = y % 2 == 0;
                else if (mask == 2) invert = x % 3 == 0;
                else if (mask == 3) invert = (x + y) % 3 == 0;
                else if (mask == 4) invert = (x / 3 + y / 2) % 2 == 0;
                else if (mask == 5) invert = (x * y) % 2 + (x * y) % 3 == 0;
                else if (mask == 6) invert = ((x * y) % 2 + (x * y) % 3) % 2 == 0;
                else invert = ((x + y) % 2 + (x * y) % 3) % 2 == 0;

                if (invert) _qrMod[mi] = !_qrMod[mi];
            }
        }
    }
}