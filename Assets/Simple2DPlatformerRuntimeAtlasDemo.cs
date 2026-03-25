using System;
using System.Collections.Generic;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.U2D;
using UnityEngine.UI;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

// Simple 2D Platformer BE2 のデモシーン上で、
// 必要になった時だけランタイム SpriteAtlas を生成し、元シーンとの違いを比較するデモ。
public sealed class Simple2DPlatformerRuntimeAtlasDemo : MonoBehaviour
{
    // 現在どちらの描画セットを表示しているか。
    private enum ViewMode
    {
        OriginalScene,
        RuntimeSpriteAtlas,
    }

    [Header("ランタイムアトラス生成")]
    [Tooltip("ランタイムアトラス生成時に Texture2D.PackTextures へ渡す余白ピクセル数。")]
    [SerializeField] private int atlasPadding = 4;
    [Tooltip("Texture2D.PackTextures に渡す初期アトラステクスチャの最大サイズ。必要なら自動で拡張する。")]
    [SerializeField] private int atlasMaxSize = 2048;
    [Tooltip("SpriteAtlasManager に登録するランタイム SpriteAtlas 名のベース文字列。")]
    [SerializeField] private string atlasName = "Simple2DPlatformerRuntimeAtlas";
    [Tooltip("アトラス生成結果の詳細を Console に出力するか。")]
    [SerializeField] private bool verboseLog = true;

    // ランタイムで生成し、このコンポーネント側で破棄責任を持つオブジェクト群。
    private readonly List<Texture2D> ownedTextures = new List<Texture2D>();
    private readonly List<Sprite> ownedSprites = new List<Sprite>();

    // 元シーンの renderer 群と、ランタイムアトラス描画用に複製した renderer 群。
    private readonly List<SpriteRenderer> originalRenderers = new List<SpriteRenderer>();
    private readonly List<SpriteRenderer> atlasRenderers = new List<SpriteRenderer>();

    // UI とランタイムアトラスの状態管理。
    private GameObject atlasRoot;
    private Canvas demoCanvas;
    private Text headerText;
    private Text metricsText;
    private RawImage atlasPreviewImage;
    private Text atlasPreviewText;
    private Button generateAtlasButton;
    private Text generateAtlasButtonText;
    private AspectRatioFitter atlasPreviewFitter;
    private Texture2D runtimeAtlasTexture;
    private string runtimeAtlasTag = string.Empty;
    private string lastSetupError = string.Empty;
    private ViewMode currentMode;
    private float smoothedFrameMs;
    private int runtimeAtlasPageCount;
    private int sceneSourceTextureCount;
    private int uniqueSceneSpriteCount;
    private bool atlasGenerated;

    private ProfilerRecorder batchesRecorder;
    private ProfilerRecorder drawCallsRecorder;
    private ProfilerRecorder setPassRecorder;

    private void Start()
    {
        SetupProfilers();

        if (!CacheSceneRenderers())
        {
            BuildFailureUi(string.IsNullOrEmpty(lastSetupError) ? "Check console for details." : lastSetupError);
            return;
        }

        BuildDemoUi();
        SetMode(ViewMode.OriginalScene);
        RefreshTexts();

        if (verboseLog)
        {
            Debug.Log(
                $"[Simple2DPlatformerRuntimeAtlasDemo] Demo ready. " +
                $"renderers={originalRenderers.Count}, uniqueSprites={uniqueSceneSpriteCount}, " +
                $"sceneTextureSheets={sceneSourceTextureCount}. Runtime atlas will be generated on demand.");
        }
    }

    private void Update()
    {
        if (headerText == null || metricsText == null)
        {
            return;
        }

        HandleInput();

        smoothedFrameMs = Mathf.Lerp(smoothedFrameMs, Time.unscaledDeltaTime * 1000f, 0.1f);
        RefreshTexts();
    }

    private void OnDestroy()
    {
        DisposeRecorder(ref batchesRecorder);
        DisposeRecorder(ref drawCallsRecorder);
        DisposeRecorder(ref setPassRecorder);

        for (var index = 0; index < originalRenderers.Count; index++)
        {
            var renderer = originalRenderers[index];
            if (renderer != null)
            {
                renderer.enabled = true;
            }
        }

        foreach (var sprite in ownedSprites)
        {
            if (sprite != null)
            {
                Destroy(sprite);
            }
        }

        foreach (var texture in ownedTextures)
        {
            if (texture != null)
            {
                Destroy(texture);
            }
        }
    }

    private bool CacheSceneRenderers()
    {
        // 実際のシーン描画対象だけを集める。UI 配下とこのデモが生成したオブジェクトは除外する。
        var sceneRenderers = FindObjectsByType<SpriteRenderer>(FindObjectsInactive.Exclude);
        var seenSpriteIds = new HashSet<string>();
        var seenTextureIds = new HashSet<string>();

        for (var index = 0; index < sceneRenderers.Length; index++)
        {
            var sceneRenderer = sceneRenderers[index];
            if (sceneRenderer == null || sceneRenderer.sprite == null)
            {
                continue;
            }

            if (sceneRenderer.GetComponentInParent<Canvas>() != null)
            {
                continue;
            }

            if (sceneRenderer.transform.IsChildOf(transform))
            {
                continue;
            }

            originalRenderers.Add(sceneRenderer);
            seenSpriteIds.Add(sceneRenderer.sprite.GetEntityId().ToString());
            seenTextureIds.Add(sceneRenderer.sprite.texture.GetEntityId().ToString());
        }

        if (originalRenderers.Count == 0)
        {
            lastSetupError = "No SpriteRenderer components were found in the Demo scene.";
            return false;
        }

        uniqueSceneSpriteCount = seenSpriteIds.Count;
        sceneSourceTextureCount = seenTextureIds.Count;
        return true;
    }

    private bool BuildAtlasVisualization()
    {
        // アトラス生成は遅延実行。生成済みなら作り直さず既存の結果を再利用する。
        if (atlasGenerated)
        {
            return true;
        }

        // 元の sprite sheet 依存を避けるため、まず各 Sprite を独立 Texture / Sprite に切り出す。
        // そのうえで各 Sprite をランタイムアトラスへ個別登録する。
        var uniqueOriginalSprites = new List<Sprite>();
        var spriteMap = new Dictionary<Sprite, Sprite>();
        var seenSpriteIds = new HashSet<string>();
        lastSetupError = string.Empty;

        for (var index = 0; index < originalRenderers.Count; index++)
        {
            var sceneRenderer = originalRenderers[index];
            if (sceneRenderer == null || sceneRenderer.sprite == null)
            {
                continue;
            }

            var spriteId = sceneRenderer.sprite.GetEntityId().ToString();
            if (!seenSpriteIds.Add(spriteId))
            {
                continue;
            }

            var sourceTexture = CreateTextureFromSprite(sceneRenderer.sprite);
            if (sourceTexture == null)
            {
                continue;
            }

            ownedTextures.Add(sourceTexture);

            var cloneSprite = CreateStandaloneSprite(sourceTexture, sceneRenderer.sprite, "_RuntimeAtlasSource");
            uniqueOriginalSprites.Add(cloneSprite);
            ownedSprites.Add(cloneSprite);
            spriteMap.Add(sceneRenderer.sprite, cloneSprite);
        }

        if (originalRenderers.Count == 0)
        {
            lastSetupError = "No SpriteRenderer components were found in the Demo scene.";
            return false;
        }

        if (uniqueOriginalSprites.Count == 0)
        {
            lastSetupError = "No source sprites were available for runtime atlas generation.";
            return false;
        }

        runtimeAtlasTag = atlasName + "_" + GetEntityId();
        runtimeAtlasTexture = CreateRuntimeSpriteAtlas(runtimeAtlasTag, uniqueOriginalSprites.ToArray());
        if (runtimeAtlasTexture == null)
        {
            if (string.IsNullOrEmpty(lastSetupError))
            {
                lastSetupError = "Runtime SpriteAtlas creation failed.";
            }

            return false;
        }

        atlasRoot = new GameObject("Runtime Atlas Clone Root");
        atlasRoot.transform.SetParent(transform, false);

        // 元シーンを直接書き換えずに比較できるよう、見た目が重なる複製 renderer 群を別 root に生成する。
        for (var index = 0; index < originalRenderers.Count; index++)
        {
            var originalRenderer = originalRenderers[index];
            if (originalRenderer == null || originalRenderer.sprite == null)
            {
                continue;
            }

            if (!spriteMap.TryGetValue(originalRenderer.sprite, out var cloneSprite))
            {
                continue;
            }

            var cloneObject = new GameObject(originalRenderer.gameObject.name + "_RuntimeAtlas", typeof(SpriteRenderer));
            cloneObject.transform.SetParent(atlasRoot.transform, false);
            cloneObject.transform.SetPositionAndRotation(originalRenderer.transform.position, originalRenderer.transform.rotation);
            cloneObject.transform.localScale = originalRenderer.transform.lossyScale;

            var cloneRenderer = cloneObject.GetComponent<SpriteRenderer>();
            CopyRendererSettings(originalRenderer, cloneRenderer, cloneSprite);
            atlasRenderers.Add(cloneRenderer);
        }

        if (atlasRenderers.Count == 0)
        {
            lastSetupError = "Runtime atlas clones could not be created.";
            return false;
        }

        atlasGenerated = true;

        if (verboseLog)
        {
            Debug.Log(
                $"[Simple2DPlatformerRuntimeAtlasDemo] Runtime atlas '{runtimeAtlasTag}' created. " +
                $"renderers={originalRenderers.Count}, uniqueSprites={uniqueOriginalSprites.Count}, " +
                $"sceneTextureSheets={sceneSourceTextureCount}, atlasPages={runtimeAtlasPageCount}.",
                this);
        }

        return true;
    }

    private void BuildFailureUi(string message)
    {
        var canvas = EnsureCanvas();
        var font = GetBuiltinFont();

        var background = CreateUiObject("Background", canvas.transform);
        Stretch(background);
        var backgroundImage = background.gameObject.AddComponent<Image>();
        backgroundImage.color = new Color(0.07f, 0.08f, 0.11f, 0.86f);

        var textRoot = CreateText("Message", canvas.transform, font, TextAnchor.MiddleCenter, 26);
        Stretch(textRoot.rectTransform);
        textRoot.text = "Simple 2D Platformer BE2 runtime atlas setup failed\n" + message;
    }

    private void BuildDemoUi()
    {
        var canvas = EnsureCanvas();
        var font = GetBuiltinFont();

        headerText = CreateText("Header", canvas.transform, font, TextAnchor.UpperLeft, 22);
        headerText.rectTransform.anchorMin = new Vector2(0f, 1f);
        headerText.rectTransform.anchorMax = new Vector2(1f, 1f);
        headerText.rectTransform.pivot = new Vector2(0.5f, 1f);
        headerText.rectTransform.offsetMin = new Vector2(24f, -108f);
        headerText.rectTransform.offsetMax = new Vector2(-404f, -20f);

        metricsText = CreateText("Metrics", canvas.transform, font, TextAnchor.LowerLeft, 20);
        metricsText.rectTransform.anchorMin = new Vector2(0f, 0f);
        metricsText.rectTransform.anchorMax = new Vector2(1f, 0f);
        metricsText.rectTransform.pivot = new Vector2(0.5f, 0f);
        metricsText.rectTransform.offsetMin = new Vector2(24f, 20f);
        metricsText.rectTransform.offsetMax = new Vector2(-24f, 190f);

        BuildPreviewPanel(canvas.transform, font);
    }

    private Canvas EnsureCanvas()
    {
        if (demoCanvas != null)
        {
            return demoCanvas;
        }

        var canvasRoot = new GameObject(
            "RuntimeAtlasDemoCanvas",
            typeof(RectTransform),
            typeof(Canvas),
            typeof(CanvasScaler),
            typeof(GraphicRaycaster));
        canvasRoot.transform.SetParent(transform, false);

        demoCanvas = canvasRoot.GetComponent<Canvas>();
        demoCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
        demoCanvas.sortingOrder = 1000;

        var scaler = canvasRoot.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 0.5f;

        return demoCanvas;
    }

    private void HandleInput()
    {
#if ENABLE_INPUT_SYSTEM
        // Project Settings が新 Input System の場合はこちらを優先する。
        var keyboard = Keyboard.current;
        if (keyboard != null)
        {
            if (keyboard.tabKey.wasPressedThisFrame || keyboard.spaceKey.wasPressedThisFrame)
            {
                ToggleMode();
                return;
            }

            if (keyboard.digit1Key.wasPressedThisFrame || keyboard.numpad1Key.wasPressedThisFrame)
            {
                SetMode(ViewMode.OriginalScene);
                return;
            }

            if (keyboard.digit2Key.wasPressedThisFrame || keyboard.numpad2Key.wasPressedThisFrame)
            {
                ActivateRuntimeAtlasMode();
                return;
            }
        }
#endif

#if ENABLE_LEGACY_INPUT_MANAGER
        if (Input.GetKeyDown(KeyCode.Tab) || Input.GetKeyDown(KeyCode.Space))
        {
            ToggleMode();
        }
        else if (Input.GetKeyDown(KeyCode.Alpha1))
        {
            SetMode(ViewMode.OriginalScene);
        }
        else if (Input.GetKeyDown(KeyCode.Alpha2))
        {
            ActivateRuntimeAtlasMode();
        }
#endif
    }

    private void ToggleMode()
    {
        if (currentMode == ViewMode.OriginalScene)
        {
            ActivateRuntimeAtlasMode();
            return;
        }

        SetMode(ViewMode.OriginalScene);
    }

    private void ActivateRuntimeAtlasMode()
    {
        if (!atlasGenerated && !BuildAtlasVisualization())
        {
            Debug.LogError("[Simple2DPlatformerRuntimeAtlasDemo] " + lastSetupError, this);
            RefreshTexts();
            return;
        }

        SetMode(ViewMode.RuntimeSpriteAtlas);
        RefreshTexts();
    }

    private void SetMode(ViewMode mode)
    {
        currentMode = mode;
        var showOriginal = mode == ViewMode.OriginalScene;

        // 両者は同じ位置に重なるよう複製しているため、表示切り替えは enable / active の切り替えだけでよい。
        for (var index = 0; index < originalRenderers.Count; index++)
        {
            var renderer = originalRenderers[index];
            if (renderer != null)
            {
                renderer.enabled = showOriginal;
            }
        }

        if (atlasRoot != null)
        {
            atlasRoot.SetActive(!showOriginal);
        }
    }

    private void RefreshTexts()
    {
        EnsureProfilers();

        headerText.text =
            "Simple 2D Platformer BE2 Runtime SpriteAtlas\n" +
            "1: original Demo scene  2: runtime SpriteAtlas clone  Tab/Space: toggle\n" +
            $"Scene renderers: {originalRenderers.Count}  Unique scene sprites: {uniqueSceneSpriteCount}  Atlas pages: {runtimeAtlasPageCount}";

        var atlasTextureLabel = runtimeAtlasTexture != null
            ? $"{runtimeAtlasTexture.width}x{runtimeAtlasTexture.height}"
            : "not generated";

        if (atlasPreviewImage != null)
        {
            atlasPreviewImage.texture = atlasGenerated ? runtimeAtlasTexture : null;
            atlasPreviewImage.color = atlasGenerated ? Color.white : new Color(1f, 1f, 1f, 0f);
        }

        if (atlasPreviewFitter != null)
        {
            atlasPreviewFitter.aspectRatio = runtimeAtlasTexture != null && runtimeAtlasTexture.height > 0
                ? (float)runtimeAtlasTexture.width / runtimeAtlasTexture.height
                : 1f;
        }

        if (atlasPreviewText != null)
        {
            atlasPreviewText.text = atlasGenerated
                ? "Generated Atlas Preview\n" +
                  $"{atlasTextureLabel}  runtime-only texture\n" +
                  (currentMode == ViewMode.RuntimeSpriteAtlas
                      ? "Active draw mode: atlas clone"
                      : "Preview only. Press 2 to render with atlas.")
                : "Generated Atlas Preview\n" +
                  "not generated yet\n" +
                  "Press the button or key 2 to generate.";
        }

        if (generateAtlasButton != null)
        {
            generateAtlasButton.interactable = !atlasGenerated;
        }

        if (generateAtlasButtonText != null)
        {
            generateAtlasButtonText.text = atlasGenerated ? "Atlas Generated" : "Generate Runtime Atlas";
        }

        if (currentMode == ViewMode.OriginalScene)
        {
            metricsText.text =
                "Mode: Original Demo scene\n" +
                $"Scene source texture sheets: {sceneSourceTextureCount}\n" +
                $"Runtime atlas status: {(atlasGenerated ? "ready" : "not generated")}\n" +
                "Render path: SpriteRenderers sample imported sprite sheet textures directly\n" +
                "Expected batching: split by texture sheet/material\n" +
                $"Frame time (smoothed): {smoothedFrameMs:F2} ms\n" +
                $"{FormatRecorder("Batches", batchesRecorder, "batches")}\n" +
                $"{FormatRecorder("Draw Calls", drawCallsRecorder, "drawCalls")}\n" +
                $"{FormatRecorder("SetPass", setPassRecorder, "setPassCalls")}\n" +
                $"Runtime atlas tag: {runtimeAtlasTag}";
            return;
        }

        metricsText.text =
            "Mode: Runtime SpriteAtlas clone\n" +
            $"Atlas clone renderers: {atlasRenderers.Count}\n" +
            $"Scene source texture sheets kept for sprite registration: {sceneSourceTextureCount}\n" +
            $"Runtime atlas pages: {runtimeAtlasPageCount}  Atlas texture size: {atlasTextureLabel}\n" +
            "Render path: cloned sprites stay separate objects, but draw-time sampling is remapped to one atlas page\n" +
            "Note: sprite.texture is not a reliable proof of runtime atlas usage in this mode\n" +
            $"Frame time (smoothed): {smoothedFrameMs:F2} ms\n" +
            $"{FormatRecorder("Batches", batchesRecorder, "batches")}\n" +
            $"{FormatRecorder("Draw Calls", drawCallsRecorder, "drawCalls")}\n" +
            $"{FormatRecorder("SetPass", setPassRecorder, "setPassCalls")}\n" +
            $"Runtime atlas tag: {runtimeAtlasTag}";
    }

    private void SetupProfilers()
    {
        EnsureProfilers();
    }

    private void EnsureProfilers()
    {
        if (!batchesRecorder.Valid)
        {
            batchesRecorder = TryStartRecorder(ProfilerCategory.Render, "Batches Count", "Total Batches Count", "Batches");
        }

        if (!drawCallsRecorder.Valid)
        {
            drawCallsRecorder = TryStartRecorder(ProfilerCategory.Render, "Draw Calls Count", "Draw Calls");
        }

        if (!setPassRecorder.Valid)
        {
            setPassRecorder = TryStartRecorder(ProfilerCategory.Render, "SetPass Calls Count", "SetPass Calls", "SetPass");
        }
    }

    private static ProfilerRecorder TryStartRecorder(ProfilerCategory category, params string[] statNames)
    {
        foreach (var statName in statNames)
        {
            try
            {
                return ProfilerRecorder.StartNew(category, statName, 1);
            }
            catch (ArgumentException)
            {
            }
        }

        return default;
    }

    private static void DisposeRecorder(ref ProfilerRecorder recorder)
    {
        if (recorder.Valid)
        {
            recorder.Dispose();
        }
    }

    private static string FormatRecorder(string label, ProfilerRecorder recorder, string editorStatsMemberName)
    {
        if (recorder.Valid)
        {
            return $"{label}: {recorder.LastValue}";
        }

#if UNITY_EDITOR
        if (TryGetEditorStatsValue(editorStatsMemberName, out var editorValue))
        {
            return $"{label}: {editorValue}";
        }
#endif

        return $"{label}: unavailable";
    }

#if UNITY_EDITOR
    private static Type editorUnityStatsType;
    private static readonly Dictionary<string, System.Reflection.MemberInfo> editorStatsMembers =
        new Dictionary<string, System.Reflection.MemberInfo>();

    private static bool TryGetEditorStatsValue(string memberName, out long value)
    {
        value = 0;
        if (string.IsNullOrEmpty(memberName))
        {
            return false;
        }

        if (editorUnityStatsType == null)
        {
            editorUnityStatsType = Type.GetType("UnityEditor.UnityStats,UnityEditor");
        }

        if (editorUnityStatsType == null)
        {
            return false;
        }

        if (!editorStatsMembers.TryGetValue(memberName, out var member))
        {
            const System.Reflection.BindingFlags flags =
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Static;

            member = (System.Reflection.MemberInfo)editorUnityStatsType.GetProperty(memberName, flags) ??
                     editorUnityStatsType.GetField(memberName, flags);
            editorStatsMembers[memberName] = member;
        }

        if (member == null)
        {
            return false;
        }

        object rawValue = null;
        if (member is System.Reflection.PropertyInfo property)
        {
            rawValue = property.GetValue(null, null);
        }
        else if (member is System.Reflection.FieldInfo field)
        {
            rawValue = field.GetValue(null);
        }

        switch (rawValue)
        {
            case int intValue:
                value = intValue;
                return true;
            case uint uintValue:
                value = uintValue;
                return true;
            case long longValue:
                value = longValue;
                return true;
            case float floatValue:
                value = Mathf.RoundToInt(floatValue);
                return true;
            default:
                return false;
        }
    }
#endif

    private static void CopyRendererSettings(SpriteRenderer source, SpriteRenderer destination, Sprite sprite)
    {
        // 見た目に効く項目だけを引き継ぎ、複製側の描画結果を元と揃える。
        destination.sprite = sprite;
        destination.sharedMaterial = source.sharedMaterial;
        destination.color = source.color;
        destination.flipX = source.flipX;
        destination.flipY = source.flipY;
        destination.maskInteraction = source.maskInteraction;
        destination.drawMode = source.drawMode;
        destination.size = source.size;
        destination.spriteSortPoint = source.spriteSortPoint;
        destination.sortingLayerID = source.sortingLayerID;
        destination.sortingOrder = source.sortingOrder;
    }

    private void BuildPreviewPanel(Transform parent, Font font)
    {
        // 実際の描画モードを切り替える前でも、生成されたアトラステクスチャ自体を確認できるように
        // シーン表示とは別の preview パネルを用意する。
        var panel = new GameObject("AtlasPreviewPanel", typeof(RectTransform), typeof(Image));
        panel.transform.SetParent(parent, false);

        var panelRect = panel.GetComponent<RectTransform>();
        panelRect.anchorMin = new Vector2(1f, 1f);
        panelRect.anchorMax = new Vector2(1f, 1f);
        panelRect.pivot = new Vector2(1f, 1f);
        panelRect.anchoredPosition = new Vector2(-24f, -24f);
        panelRect.sizeDelta = new Vector2(360f, 360f);

        var panelImage = panel.GetComponent<Image>();
        panelImage.color = new Color(0.04f, 0.05f, 0.08f, 0.86f);

        var buttonObject = new GameObject("GenerateAtlasButton", typeof(RectTransform), typeof(Image), typeof(Button));
        buttonObject.transform.SetParent(panel.transform, false);

        var buttonRect = buttonObject.GetComponent<RectTransform>();
        buttonRect.anchorMin = new Vector2(0f, 1f);
        buttonRect.anchorMax = new Vector2(1f, 1f);
        buttonRect.pivot = new Vector2(0.5f, 1f);
        buttonRect.offsetMin = new Vector2(16f, -52f);
        buttonRect.offsetMax = new Vector2(-16f, -16f);

        var buttonImage = buttonObject.GetComponent<Image>();
        buttonImage.color = new Color(0.19f, 0.44f, 0.78f, 0.96f);

        generateAtlasButton = buttonObject.GetComponent<Button>();
        generateAtlasButton.targetGraphic = buttonImage;
        generateAtlasButton.onClick.AddListener(ActivateRuntimeAtlasMode);

        generateAtlasButtonText = CreateText("GenerateAtlasButtonText", buttonObject.transform, font, TextAnchor.MiddleCenter, 18);
        Stretch(generateAtlasButtonText.rectTransform);
        generateAtlasButtonText.text = "Generate Runtime Atlas";

        atlasPreviewText = CreateText("AtlasPreviewText", panel.transform, font, TextAnchor.UpperLeft, 18);
        atlasPreviewText.rectTransform.anchorMin = new Vector2(0f, 1f);
        atlasPreviewText.rectTransform.anchorMax = new Vector2(1f, 1f);
        atlasPreviewText.rectTransform.pivot = new Vector2(0.5f, 1f);
        atlasPreviewText.rectTransform.offsetMin = new Vector2(16f, -128f);
        atlasPreviewText.rectTransform.offsetMax = new Vector2(-16f, -60f);

        var frame = new GameObject("AtlasPreviewFrame", typeof(RectTransform), typeof(Image));
        frame.transform.SetParent(panel.transform, false);

        var frameRect = frame.GetComponent<RectTransform>();
        frameRect.anchorMin = new Vector2(0f, 0f);
        frameRect.anchorMax = new Vector2(1f, 1f);
        frameRect.offsetMin = new Vector2(16f, 16f);
        frameRect.offsetMax = new Vector2(-16f, -136f);

        var frameImage = frame.GetComponent<Image>();
        frameImage.color = new Color(1f, 1f, 1f, 0.08f);

        var preview = new GameObject("AtlasPreviewImage", typeof(RectTransform), typeof(RawImage), typeof(AspectRatioFitter));
        preview.transform.SetParent(frame.transform, false);

        var previewRect = preview.GetComponent<RectTransform>();
        Stretch(previewRect);

        atlasPreviewImage = preview.GetComponent<RawImage>();
        atlasPreviewImage.texture = runtimeAtlasTexture;
        atlasPreviewImage.color = new Color(1f, 1f, 1f, 0f);

        atlasPreviewFitter = preview.GetComponent<AspectRatioFitter>();
        atlasPreviewFitter.aspectMode = AspectRatioFitter.AspectMode.FitInParent;
        atlasPreviewFitter.aspectRatio = runtimeAtlasTexture != null && runtimeAtlasTexture.height > 0
            ? (float)runtimeAtlasTexture.width / runtimeAtlasTexture.height
            : 1f;
    }

    private Texture2D CreateRuntimeSpriteAtlas(string atlasTag, Sprite[] sprites)
    {
        try
        {
            // PackTextures で物理的な atlas texture を作り、
            // SpriteAtlasManager へ「各 Sprite が atlas のどこを参照するか」を登録する。
            var inputTextures = new Texture2D[sprites.Length];
            for (var index = 0; index < sprites.Length; index++)
            {
                inputTextures[index] = sprites[index].texture;
            }

            var atlasTexture = PackAtlasTextureWithoutScaling(atlasTag, inputTextures, out var packedRects);
            if (atlasTexture == null)
            {
                if (string.IsNullOrEmpty(lastSetupError))
                {
                    lastSetupError = "Runtime SpriteAtlas packing failed.";
                }

                return null;
            }

            var packedTextures = new TextureData[1];
            packedTextures[0].texture = atlasTexture.GetEntityId();
            packedTextures[0].mapName = "_MainTex";

            var page = new AtlasPage();
            page.packedTextures = packedTextures;
            page.assets = new ObjectData[sprites.Length];

            for (var index = 0; index < sprites.Length; index++)
            {
                var packedRect = packedRects[index];
                var x = Mathf.RoundToInt(packedRect.x * atlasTexture.width);
                var y = Mathf.RoundToInt(packedRect.y * atlasTexture.height);

                var objectData = new ObjectData();
                objectData.asset = sprites[index].GetEntityId();
                objectData.packInfo = new Vector4(x, y, 0f, 0f);
                page.assets[index] = objectData;
            }

            var config = new SpriteAtlasRuntimeConfig();
            config.scaleMultiplier = 1f;

            SpriteAtlasManager.CreateSpriteAtlas(atlasTag, config, new[] { page });
            runtimeAtlasPageCount = 1;
            ownedTextures.Add(atlasTexture);
            return atlasTexture;
        }
        catch (Exception exception)
        {
            lastSetupError = exception.Message;
            Debug.LogException(exception, this);
            return null;
        }
    }

    private Texture2D PackAtlasTextureWithoutScaling(string atlasTag, Texture2D[] inputTextures, out Rect[] packedRects)
    {
        packedRects = null;

        var maxSupportedAtlasSize = Mathf.Max(32, SystemInfo.maxTextureSize);
        var requestedAtlasSize = Mathf.Min(
            maxSupportedAtlasSize,
            Mathf.NextPowerOfTwo(Mathf.Max(32, atlasMaxSize)));

        while (requestedAtlasSize <= maxSupportedAtlasSize)
        {
            var atlasTexture = new Texture2D(2, 2, TextureFormat.RGBA32, false, false);
            atlasTexture.name = atlasTag;
            atlasTexture.filterMode = FilterMode.Point;
            atlasTexture.wrapMode = TextureWrapMode.Clamp;

            packedRects = atlasTexture.PackTextures(inputTextures, atlasPadding, requestedAtlasSize, false);
            atlasTexture.Apply(false, false);

            var packedScale = CalculatePackedScale(inputTextures, packedRects, atlasTexture);
            if (packedScale >= 0.999f)
            {
                if (verboseLog && atlasTexture.width > atlasMaxSize)
                {
                    Debug.Log(
                        $"[Simple2DPlatformerRuntimeAtlasDemo] Atlas size auto-expanded from {atlasMaxSize} to {atlasTexture.width} to avoid sprite downscaling.",
                        this);
                }

                return atlasTexture;
            }

            if (verboseLog)
            {
                Debug.LogWarning(
                    $"[Simple2DPlatformerRuntimeAtlasDemo] Atlas size {atlasTexture.width} caused sprite downscaling ({packedScale:F3}). Retrying with a larger atlas.",
                    this);
            }

            DestroyOwnedTexture(atlasTexture);

            if (requestedAtlasSize == maxSupportedAtlasSize)
            {
                break;
            }

            requestedAtlasSize = Mathf.Min(maxSupportedAtlasSize, requestedAtlasSize * 2);
        }

        lastSetupError =
            $"The runtime atlas still requires sprite downscaling even at {maxSupportedAtlasSize}px. " +
            "Increase atlas size or reduce the number of unique sprites in view.";
        return null;
    }

    private static float CalculatePackedScale(Texture2D[] inputTextures, Rect[] packedRects, Texture2D atlasTexture)
    {
        var minScale = 1f;

        for (var index = 0; index < inputTextures.Length; index++)
        {
            var inputTexture = inputTextures[index];
            if (inputTexture == null)
            {
                continue;
            }

            var packedRect = packedRects[index];
            var packedWidth = packedRect.width * atlasTexture.width;
            var packedHeight = packedRect.height * atlasTexture.height;
            if (inputTexture.width <= 0 || inputTexture.height <= 0)
            {
                continue;
            }

            var widthScale = packedWidth / inputTexture.width;
            var heightScale = packedHeight / inputTexture.height;
            minScale = Mathf.Min(minScale, widthScale, heightScale);
        }

        return minScale;
    }

    private static void DestroyOwnedTexture(Texture2D texture)
    {
        if (texture == null)
        {
            return;
        }

        if (Application.isPlaying)
        {
            Destroy(texture);
            return;
        }

        DestroyImmediate(texture);
    }

    private static Texture2D CreateTextureFromSprite(Sprite sourceSprite)
    {
        // sprite sheet 全体ではなく、対象 Sprite の矩形だけを抜き出して独立 Texture を作る。
        var width = Mathf.RoundToInt(sourceSprite.textureRect.width);
        var height = Mathf.RoundToInt(sourceSprite.textureRect.height);
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        var temporary = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
        temporary.filterMode = FilterMode.Point;
        var previous = RenderTexture.active;

        try
        {
            RenderTexture.active = temporary;
            GL.Clear(true, true, Color.clear);
            GL.PushMatrix();
            try
            {
                GL.LoadPixelMatrix(0f, width, height, 0f);

                var sourceTexture = sourceSprite.texture;
                var spriteRect = sourceSprite.textureRect;
                var uvRect = new Rect(
                    spriteRect.x / sourceTexture.width,
                    spriteRect.y / sourceTexture.height,
                    spriteRect.width / sourceTexture.width,
                    spriteRect.height / sourceTexture.height);

                Graphics.DrawTexture(new Rect(0f, 0f, width, height), sourceTexture, uvRect, 0, 0, 0, 0);
            }
            finally
            {
                GL.PopMatrix();
            }

            var texture = new Texture2D(width, height, TextureFormat.RGBA32, false, false);
            texture.name = sourceSprite.name + "_Source";
            texture.filterMode = FilterMode.Point;
            texture.wrapMode = TextureWrapMode.Clamp;
            texture.ReadPixels(new Rect(0f, 0f, width, height), 0, 0);
            texture.Apply(false, false);
            return texture;
        }
        finally
        {
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(temporary);
        }
    }

    private static Sprite CreateStandaloneSprite(Texture2D texture, Sprite sourceSprite, string suffix)
    {
        // pivot / pixelsPerUnit / border を引き継ぎ、元 Sprite と同じ見え方になるようにする。
        var pivot = new Vector2(
            sourceSprite.pivot.x / sourceSprite.rect.width,
            sourceSprite.pivot.y / sourceSprite.rect.height);

        var sprite = Sprite.Create(
            texture,
            new Rect(0f, 0f, texture.width, texture.height),
            pivot,
            sourceSprite.pixelsPerUnit,
            0,
            SpriteMeshType.FullRect,
            sourceSprite.border);
        sprite.name = sourceSprite.name + suffix;
        return sprite;
    }

    private static Font GetBuiltinFont()
    {
        return Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
    }

    private static Text CreateText(string objectName, Transform parent, Font font, TextAnchor alignment, int fontSize)
    {
        var textObject = new GameObject(objectName, typeof(RectTransform), typeof(Text));
        textObject.transform.SetParent(parent, false);

        var text = textObject.GetComponent<Text>();
        text.font = font;
        text.fontSize = fontSize;
        text.alignment = alignment;
        text.color = Color.white;
        text.horizontalOverflow = HorizontalWrapMode.Wrap;
        text.verticalOverflow = VerticalWrapMode.Overflow;
        return text;
    }

    private static RectTransform CreateUiObject(string objectName, Transform parent)
    {
        var uiObject = new GameObject(objectName, typeof(RectTransform));
        uiObject.transform.SetParent(parent, false);
        return uiObject.GetComponent<RectTransform>();
    }

    private static void Stretch(RectTransform rectTransform)
    {
        rectTransform.anchorMin = Vector2.zero;
        rectTransform.anchorMax = Vector2.one;
        rectTransform.offsetMin = Vector2.zero;
        rectTransform.offsetMax = Vector2.zero;
    }
}
