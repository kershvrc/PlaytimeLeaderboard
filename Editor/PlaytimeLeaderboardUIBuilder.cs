#if UNITY_EDITOR
using TMPro;
using UdonSharpEditor;
using UnityEditor;
using UnityEditor.Events;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using VRC.SDK3.Components;
using VRC.Udon;

/// <summary>
/// Editor tool: Tools > Playtime Leaderboard > Create Leaderboard UI
///
/// Builds the complete interactive UI as a prefab:
///  - leaderboard text + mode label + "Cycle Mode" button
///  - "Generate Sync Link" button, URL input, QR code image, sync status, server status
///  - PlaytimeLeaderboard component with every field assigned and both buttons wired
///  - VRC UI Shape + collider so the buttons work in VRChat
///
/// IMPORTANT: put this file inside a folder named "Editor" (e.g. Assets/PlaytimeLeaderboard/Editor/).
/// PlaytimeLeaderboard.cs goes outside the Editor folder.
/// </summary>
public static class PlaytimeLeaderboardUIBuilder
{
    private const string PrefabFolder = "Assets/PlaytimeLeaderboard";
    private const string PrefabPath = PrefabFolder + "/PlaytimeLeaderboardUI.prefab";

    private const float W = 640f;
    private const float H = 910f;

    private static readonly Color PanelColor = new Color(0.05f, 0.06f, 0.09f, 0.94f);
    private static readonly Color AccentColor = new Color(1f, 0.835f, 0.29f, 1f);
    private static readonly Color MutedText = new Color(1f, 1f, 1f, 0.6f);
    private static readonly Color ButtonColor = new Color(0.16f, 0.18f, 0.26f, 1f);
    private static readonly Color ButtonHover = new Color(0.24f, 0.27f, 0.38f, 1f);
    private static readonly Color ButtonPressed = new Color(1f, 0.835f, 0.29f, 1f);

    [MenuItem("Tools/KershVRC/Playtime Leaderboard/Create Leaderboard UI")]
    public static void Create()
    {
        // ---------------------------------------------------------------- root canvas
        GameObject root = new GameObject("PlaytimeLeaderboardUI");
        Undo.RegisterCreatedObjectUndo(root, "Create Playtime Leaderboard UI");

        Canvas canvas = root.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.WorldSpace;
        root.AddComponent<GraphicRaycaster>();

        RectTransform rootRect = root.GetComponent<RectTransform>();
        rootRect.sizeDelta = new Vector2(W, H);
        rootRect.localScale = Vector3.one * 0.0018f; // about 1.15m x 1.64m in the world

        // Collider + VRC UI Shape so VRChat lets players click the buttons
        BoxCollider col = root.AddComponent<BoxCollider>();
        col.isTrigger = true;
        col.center = Vector3.zero;
        col.size = new Vector3(W, H, 1f);
        root.AddComponent<VRCUiShape>();

        // ---------------------------------------------------------------- background + accent
        GameObject bg = CreateRect("Background", root.transform);
        bg.AddComponent<Image>().color = PanelColor;
        Stretch(bg.GetComponent<RectTransform>(), 0f);

        GameObject bar = CreateRect("AccentBar", root.transform);
        bar.AddComponent<Image>().color = AccentColor;
        SetRect(bar, 0f, 0f, W, 8f);

        // ---------------------------------------------------------------- leaderboard section
        TextMeshProUGUI boardText = CreateText(root.transform, "BoardText", "Loading playtime...",
            28f, TextAlignmentOptions.TopLeft, Color.white, 24f, 22f, 592f, 420f);

        TextMeshProUGUI modeLabel = CreateText(root.transform, "ModeLabel", "Mode: Mixed (Live Priority)",
            24f, TextAlignmentOptions.MidlineLeft, MutedText, 24f, 450f, 400f, 44f);

        Button cycleButton = CreateButton(root.transform, "CycleModeButton", "Cycle Mode", 440f, 450f, 176f, 44f);

        GameObject divider = CreateRect("Divider", root.transform);
        divider.AddComponent<Image>().color = new Color(1f, 1f, 1f, 0.12f);
        SetRect(divider, 24f, 506f, 592f, 2f);

        // ---------------------------------------------------------------- sync section
        CreateText(root.transform, "SyncTitle", "<b>Save your time to the server</b>",
            26f, TextAlignmentOptions.MidlineLeft, Color.white, 24f, 520f, 592f, 36f);

        Button generateButton = CreateButton(root.transform, "GenerateSyncButton", "Generate Sync Link", 24f, 568f, 320f, 56f);

        TextMeshProUGUI syncStatus = CreateText(root.transform, "SyncStatusText",
            "Press the button, then copy the link or scan the QR code with your phone.",
            22f, TextAlignmentOptions.TopLeft, MutedText, 24f, 636f, 320f, 150f);

        // QR code (square, white until a code is generated)
        GameObject qrObj = CreateRect("QrCode", root.transform);
        RawImage qr = qrObj.AddComponent<RawImage>();
        qr.color = Color.white;
        qr.raycastTarget = false;
        SetRect(qrObj, 360f, 568f, 256f, 256f);

        TMP_InputField urlInput = CreateInputField(root.transform, "SyncUrlInput", 24f, 828f, 592f, 44f);

        TextMeshProUGUI serverStatus = CreateText(root.transform, "ServerStatusText", "Server: waiting...",
            20f, TextAlignmentOptions.MidlineLeft, MutedText, 24f, 876f, 592f, 28f);

        // ---------------------------------------------------------------- UdonSharp behaviour
        PlaytimeLeaderboard board = UdonSharpUndo.AddComponent<PlaytimeLeaderboard>(root);
        board.boardText = boardText;
        board.modeLabelText = modeLabel;
        board.syncUrlInput = urlInput;
        board.qrCodeImage = qr;
        board.syncStatusText = syncStatus;
        board.serverStatusText = serverStatus;
        board.maxRows = 10;
        board.saveInterval = 30f;
        board.refreshInterval = 5f;
        board.maxNameLength = 18;
        board.localHighlightHex = "FFD54A";
        UdonSharpEditorUtility.CopyProxyToUdon(board);
        EditorUtility.SetDirty(board);

        // Wire the buttons to the Udon behaviour (OnClick -> UdonBehaviour.SendCustomEvent)
        UdonBehaviour udon = UdonSharpEditorUtility.GetBackingUdonBehaviour(board);
        WireButton(cycleButton, udon, "CycleMode");
        WireButton(generateButton, udon, "GenerateSyncUrl");

        // ---------------------------------------------------------------- place + save prefab
        SceneView view = SceneView.lastActiveSceneView;
        if (view != null)
        {
            Transform cam = view.camera.transform;
            root.transform.position = cam.position + cam.forward * 3f;
            root.transform.rotation = Quaternion.LookRotation(cam.forward, Vector3.up);
        }

        if (!AssetDatabase.IsValidFolder(PrefabFolder))
        {
            AssetDatabase.CreateFolder("Assets", "PlaytimeLeaderboard");
        }

        GameObject prefabInstance = PrefabUtility.SaveAsPrefabAssetAndConnect(
            root, PrefabPath, InteractionMode.UserAction);

        Selection.activeGameObject = prefabInstance;
        EditorGUIUtility.PingObject(prefabInstance);
        Debug.Log("[PlaytimeLeaderboard] Created UI prefab at " + PrefabPath
            + ". Remember to set 'Leaderboard Url' on the PlaytimeLeaderboard component.");
    }

    // ================================================================ helpers

    private static void WireButton(Button button, UdonBehaviour udon, string eventName)
    {
        UnityEventTools.AddStringPersistentListener(
            button.onClick, new UnityAction<string>(udon.SendCustomEvent), eventName);
    }

    private static GameObject CreateRect(string name, Transform parent)
    {
        GameObject go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, false);
        return go;
    }

    // Positions by top-left corner, in canvas units (x right, y down).
    private static void SetRect(GameObject go, float x, float y, float w, float h)
    {
        RectTransform r = go.GetComponent<RectTransform>();
        r.anchorMin = new Vector2(0f, 1f);
        r.anchorMax = new Vector2(0f, 1f);
        r.pivot = new Vector2(0f, 1f);
        r.anchoredPosition = new Vector2(x, -y);
        r.sizeDelta = new Vector2(w, h);
    }

    private static void Stretch(RectTransform r, float pad)
    {
        r.anchorMin = Vector2.zero;
        r.anchorMax = Vector2.one;
        r.offsetMin = new Vector2(pad, pad);
        r.offsetMax = new Vector2(-pad, -pad);
    }

    private static TextMeshProUGUI CreateText(Transform parent, string name, string text, float size,
        TextAlignmentOptions align, Color color, float x, float y, float w, float h)
    {
        GameObject go = CreateRect(name, parent);
        SetRect(go, x, y, w, h);

        TextMeshProUGUI t = go.AddComponent<TextMeshProUGUI>();
        t.text = text;
        t.fontSize = size;
        t.enableAutoSizing = false;
        t.richText = true;
        t.alignment = align;
        t.color = color;
        t.raycastTarget = false;
        t.overflowMode = TextOverflowModes.Truncate;
        return t;
    }

    private static Button CreateButton(Transform parent, string name, string label, float x, float y, float w, float h)
    {
        GameObject go = CreateRect(name, parent);
        SetRect(go, x, y, w, h);

        Image img = go.AddComponent<Image>();
        img.color = Color.white;

        Button btn = go.AddComponent<Button>();
        btn.targetGraphic = img;

        ColorBlock cb = btn.colors;
        cb.normalColor = ButtonColor;
        cb.highlightedColor = ButtonHover;
        cb.pressedColor = ButtonPressed;
        cb.selectedColor = ButtonColor;
        cb.colorMultiplier = 1f;
        cb.fadeDuration = 0.08f;
        btn.colors = cb;

        GameObject labelObj = CreateRect("Label", go.transform);
        Stretch(labelObj.GetComponent<RectTransform>(), 6f);
        TextMeshProUGUI t = labelObj.AddComponent<TextMeshProUGUI>();
        t.text = label;
        t.fontSize = 24f;
        t.alignment = TextAlignmentOptions.Center;
        t.color = Color.white;
        t.raycastTarget = false;
        t.enableAutoSizing = false;
        t.overflowMode = TextOverflowModes.Truncate;

        return btn;
    }

    private static TMP_InputField CreateInputField(Transform parent, string name, float x, float y, float w, float h)
    {
        GameObject go = CreateRect(name, parent);
        SetRect(go, x, y, w, h);

        Image bg = go.AddComponent<Image>();
        bg.color = new Color(0.12f, 0.13f, 0.18f, 1f);

        TMP_InputField input = go.AddComponent<TMP_InputField>();

        GameObject area = CreateRect("Text Area", go.transform);
        Stretch(area.GetComponent<RectTransform>(), 8f);
        area.AddComponent<RectMask2D>();

        GameObject phObj = CreateRect("Placeholder", area.transform);
        Stretch(phObj.GetComponent<RectTransform>(), 0f);
        TextMeshProUGUI placeholder = phObj.AddComponent<TextMeshProUGUI>();
        placeholder.text = "Your sync link will appear here...";
        placeholder.fontSize = 20f;
        placeholder.fontStyle = FontStyles.Italic;
        placeholder.color = new Color(1f, 1f, 1f, 0.35f);
        placeholder.alignment = TextAlignmentOptions.MidlineLeft;
        placeholder.raycastTarget = false;

        GameObject txtObj = CreateRect("Text", area.transform);
        Stretch(txtObj.GetComponent<RectTransform>(), 0f);
        TextMeshProUGUI text = txtObj.AddComponent<TextMeshProUGUI>();
        text.text = "";
        text.fontSize = 20f;
        text.color = Color.white;
        text.alignment = TextAlignmentOptions.MidlineLeft;
        text.raycastTarget = false;

        input.textViewport = area.GetComponent<RectTransform>();
        input.textComponent = text;
        input.placeholder = placeholder;
        input.fontAsset = text.font;
        input.lineType = TMP_InputField.LineType.SingleLine;
        input.characterLimit = 0;
        input.readOnly = true; // selectable/copyable but not editable

        return input;
    }
}
#endif