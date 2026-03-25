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
// 「一部だけ既存Atlas化した状態」から、ランタイムで別の画像群を追加した新Atlasへ差し替える流れを比較するデモ。
public sealed class Simple2DPlatformerRuntimeAtlasDemo : MonoBehaviour
{
    // 現在どの描画セットを表示しているか。
    private enum ViewMode
    {
        OriginalScene,
        PreparedPartialAtlas,
        ExpandedRuntimeAtlas,
    }

    [Header("ランタイムアトラス生成")]
    [Tooltip("ランタイムアトラス生成時に Texture2D.PackTextures へ渡す余白ピクセル数。")]
    [SerializeField] private int atlasPadding = 4;
    [Tooltip("Texture2D.PackTextures に渡す初期アトラステクスチャの最大サイズ。必要なら自動で拡張する。")]
    [SerializeField] private int atlasMaxSize = 2048;
    [Tooltip("『追加後の統合Atlas』を SpriteAtlasManager に登録する際のベース文字列。")]
    [SerializeField] private string atlasName = "Simple2DPlatformerRuntimeAtlas";
    [Tooltip("『元から用意されていたAtlas』相当の部分Atlasを登録する際のベース文字列。")]
    [SerializeField] private string preparedAtlasName = "Simple2DPlatformerPreparedAtlas";
    [Tooltip("アトラス生成結果の詳細を Console に出力するか。")]
    [SerializeField] private bool verboseLog = true;

    [Header("既存Atlas想定の対象抽出")]
    [Tooltip("空でなければ、この接頭辞で始まる SpriteRenderer 名を『既存Atlas適用済み対象』として扱う。")]
    [SerializeField] private string preparedRendererNamePrefix = "Showcase ";
    [Tooltip("空でなければ、この GameObject 名の配下を『後からAtlasへ追加する対象』として扱う。")]
    [SerializeField] private string runtimeAppendRootName = "Gem Showcase";

    // ランタイムで生成し、このコンポーネント側で破棄責任を持つオブジェクト群。
    private readonly List<Texture2D> ownedTextures = new List<Texture2D>();
    private readonly List<Sprite> ownedSprites = new List<Sprite>();

    // 元シーンの renderer 群と、比較用に生成する clone 群。
    private readonly List<SpriteRenderer> originalRenderers = new List<SpriteRenderer>();
    private readonly List<SpriteRenderer> preparedTargetOriginalRenderers = new List<SpriteRenderer>();
    private readonly List<SpriteRenderer> appendTargetOriginalRenderers = new List<SpriteRenderer>();
    private readonly List<SpriteRenderer> mergedTargetOriginalRenderers = new List<SpriteRenderer>();
    private readonly List<SpriteRenderer> preparedAtlasRenderers = new List<SpriteRenderer>();
    private readonly List<SpriteRenderer> expandedAtlasRenderers = new List<SpriteRenderer>();

    // UI とランタイムアトラスの状態管理。
    private GameObject preparedAtlasRoot;
    private GameObject expandedAtlasRoot;
    private Canvas demoCanvas;
    private Text headerText;
    private Text metricsText;
    private RawImage atlasPreviewImage;
    private Text atlasPreviewText;
    private Button generatePreparedAtlasButton;
    private Text generatePreparedAtlasButtonText;
    private Button generateExpandedAtlasButton;
    private Text generateExpandedAtlasButtonText;
    private AspectRatioFitter atlasPreviewFitter;
    private Texture2D preparedAtlasTexture;
    private Texture2D expandedAtlasTexture;
    private string preparedAtlasTag = string.Empty;
    private string expandedAtlasTag = string.Empty;
    private string lastSetupError = string.Empty;
    private ViewMode currentMode;
    private float smoothedFrameMs;
    private int preparedAtlasPageCount;
    private int expandedAtlasPageCount;
    private int sceneSourceTextureCount;
    private int uniqueSceneSpriteCount;
    private int preparedTargetUniqueSpriteCount;
    private int preparedTargetSourceTextureCount;
    private int appendTargetUniqueSpriteCount;
    private int appendTargetSourceTextureCount;
    private int mergedTargetUniqueSpriteCount;
    private int mergedTargetSourceTextureCount;
    private bool preparedAtlasGenerated;
    private bool expandedAtlasGenerated;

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
                $"sceneRenderers={originalRenderers.Count}, uniqueSceneSprites={uniqueSceneSpriteCount}, " +
                $"sceneTextureSheets={sceneSourceTextureCount}, preparedTargets={preparedTargetOriginalRenderers.Count}, " +
                $"appendTargets={appendTargetOriginalRenderers.Count}.", this);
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
        originalRenderers.Clear();
        preparedTargetOriginalRenderers.Clear();
        appendTargetOriginalRenderers.Clear();
        mergedTargetOriginalRenderers.Clear();

        // 実際のシーン描画対象だけを集める。UI 配下とこのデモが生成したオブジェクトは除外する。
        var sceneRenderers = FindObjectsByType<SpriteRenderer>(FindObjectsInactive.Exclude);
        var sceneSpriteIds = new HashSet<string>();
        var sceneTextureIds = new HashSet<string>();
        var preparedSpriteIds = new HashSet<string>();
        var preparedTextureIds = new HashSet<string>();
        var appendSpriteIds = new HashSet<string>();
        var appendTextureIds = new HashSet<string>();
        var mergedSpriteIds = new HashSet<string>();
        var mergedTextureIds = new HashSet<string>();
        var mergedRendererIds = new HashSet<int>();
        var gemShowcaseRoot = FindAppendTargetRoot();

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
            TrackSpriteUsage(sceneRenderer, sceneSpriteIds, sceneTextureIds);

            var isPreparedTarget = IsPreparedTargetRenderer(sceneRenderer, gemShowcaseRoot);
            var isAppendTarget = IsAppendTargetRenderer(sceneRenderer, gemShowcaseRoot);

            if (isPreparedTarget)
            {
                preparedTargetOriginalRenderers.Add(sceneRenderer);
                TrackSpriteUsage(sceneRenderer, preparedSpriteIds, preparedTextureIds);
                if (mergedRendererIds.Add(sceneRenderer.GetInstanceID()))
                {
                    mergedTargetOriginalRenderers.Add(sceneRenderer);
                    TrackSpriteUsage(sceneRenderer, mergedSpriteIds, mergedTextureIds);
                }
            }

            if (isAppendTarget)
            {
                appendTargetOriginalRenderers.Add(sceneRenderer);
                TrackSpriteUsage(sceneRenderer, appendSpriteIds, appendTextureIds);
                if (mergedRendererIds.Add(sceneRenderer.GetInstanceID()))
                {
                    mergedTargetOriginalRenderers.Add(sceneRenderer);
                    TrackSpriteUsage(sceneRenderer, mergedSpriteIds, mergedTextureIds);
                }
            }
        }

        if (originalRenderers.Count == 0)
        {
            lastSetupError = "No SpriteRenderer components were found in the Demo scene.";
            return false;
        }

        uniqueSceneSpriteCount = sceneSpriteIds.Count;
        sceneSourceTextureCount = sceneTextureIds.Count;
        preparedTargetUniqueSpriteCount = preparedSpriteIds.Count;
        preparedTargetSourceTextureCount = preparedTextureIds.Count;
        appendTargetUniqueSpriteCount = appendSpriteIds.Count;
        appendTargetSourceTextureCount = appendTextureIds.Count;
        mergedTargetUniqueSpriteCount = mergedSpriteIds.Count;
        mergedTargetSourceTextureCount = mergedTextureIds.Count;

        if (preparedTargetOriginalRenderers.Count == 0)
        {
            Debug.LogWarning(
                "[Simple2DPlatformerRuntimeAtlasDemo] No prepared-atlas targets were detected. " +
                "Check preparedRendererNamePrefix or the scene naming.",
                this);
        }

        if (appendTargetOriginalRenderers.Count == 0)
        {
            Debug.LogWarning(
                "[Simple2DPlatformerRuntimeAtlasDemo] No runtime-append targets were detected. " +
                "Check runtimeAppendRootName or the Gem Showcase object.",
                this);
        }

        return true;
    }

    private bool BuildPreparedAtlasVisualization()
    {
        if (preparedAtlasGenerated)
        {
            return true;
        }

        if (!CreateAtlasVisualization(
                preparedTargetOriginalRenderers,
                preparedAtlasRenderers,
                preparedAtlasName,
                "Prepared Atlas Clone Root",
                "_PreparedAtlas",
                "_PreparedAtlasSource",
                out preparedAtlasRoot,
                out preparedAtlasTexture,
                out preparedAtlasTag,
                out preparedAtlasPageCount))
        {
            return false;
        }

        preparedAtlasGenerated = true;

        if (verboseLog)
        {
            Debug.Log(
                $"[Simple2DPlatformerRuntimeAtlasDemo] Prepared partial atlas '{preparedAtlasTag}' created. " +
                $"targetRenderers={preparedTargetOriginalRenderers.Count}, uniqueSprites={preparedTargetUniqueSpriteCount}, " +
                $"sourceTextureSheets={preparedTargetSourceTextureCount}, atlasPages={preparedAtlasPageCount}.",
                this);
        }

        return true;
    }

    private bool BuildExpandedAtlasVisualization()
    {
        if (expandedAtlasGenerated)
        {
            return true;
        }

        if (!preparedAtlasGenerated && !BuildPreparedAtlasVisualization())
        {
            return false;
        }

        if (!CreateAtlasVisualization(
                mergedTargetOriginalRenderers,
                expandedAtlasRenderers,
                atlasName,
                "Expanded Runtime Atlas Clone Root",
                "_ExpandedRuntimeAtlas",
                "_ExpandedRuntimeAtlasSource",
                out expandedAtlasRoot,
                out expandedAtlasTexture,
                out expandedAtlasTag,
                out expandedAtlasPageCount))
        {
            return false;
        }

        expandedAtlasGenerated = true;

        if (verboseLog)
        {
            Debug.Log(
                $"[Simple2DPlatformerRuntimeAtlasDemo] Expanded runtime atlas '{expandedAtlasTag}' created. " +
                $"mergedTargets={mergedTargetOriginalRenderers.Count}, uniqueSprites={mergedTargetUniqueSpriteCount}, " +
                $"sourceTextureSheets={mergedTargetSourceTextureCount}, atlasPages={expandedAtlasPageCount}.",
                this);
        }

        return true;
    }

    private bool CreateAtlasVisualization(
        List<SpriteRenderer> sourceRenderers,
        List<SpriteRenderer> destinationRenderers,
        string atlasTagBase,
        string atlasRootName,
        string cloneObjectSuffix,
        string spriteCloneSuffix,
        out GameObject atlasRootObject,
        out Texture2D atlasTexture,
        out string atlasTag,
        out int atlasPageCount)
    {
        atlasRootObject = null;
        atlasTexture = null;
        atlasTag = string.Empty;
        atlasPageCount = 0;
        lastSetupError = string.Empty;
        destinationRenderers.Clear();

        if (sourceRenderers == null || sourceRenderers.Count == 0)
        {
            lastSetupError = "No source SpriteRenderer components were available for runtime atlas generation.";
            return false;
        }

        // 元の sprite sheet 依存を避けるため、まず各 Sprite を独立 Texture / Sprite に切り出す。
        // そのうえで各 Sprite をランタイムアトラスへ個別登録する。
        var uniqueOriginalSprites = new List<Sprite>();
        var spriteMap = new Dictionary<Sprite, Sprite>();
        var seenSpriteIds = new HashSet<string>();

        for (var index = 0; index < sourceRenderers.Count; index++)
        {
            var sceneRenderer = sourceRenderers[index];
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

            var cloneSprite = CreateStandaloneSprite(sourceTexture, sceneRenderer.sprite, spriteCloneSuffix);
            uniqueOriginalSprites.Add(cloneSprite);
            ownedSprites.Add(cloneSprite);
            spriteMap.Add(sceneRenderer.sprite, cloneSprite);
        }

        if (uniqueOriginalSprites.Count == 0)
        {
            lastSetupError = "No source sprites were available for runtime atlas generation.";
            return false;
        }

        atlasTag = atlasTagBase + "_" + GetEntityId();
        atlasTexture = CreateRuntimeSpriteAtlas(atlasTag, uniqueOriginalSprites.ToArray(), out atlasPageCount);
        if (atlasTexture == null)
        {
            if (string.IsNullOrEmpty(lastSetupError))
            {
                lastSetupError = "Runtime SpriteAtlas creation failed.";
            }

            return false;
        }

        atlasRootObject = new GameObject(atlasRootName);
        atlasRootObject.transform.SetParent(transform, false);

        // 元シーンを直接書き換えずに比較できるよう、見た目が重なる複製 renderer 群を別 root に生成する。
        for (var index = 0; index < sourceRenderers.Count; index++)
        {
            var originalRenderer = sourceRenderers[index];
            if (originalRenderer == null || originalRenderer.sprite == null)
            {
                continue;
            }

            if (!spriteMap.TryGetValue(originalRenderer.sprite, out var cloneSprite))
            {
                continue;
            }

            var cloneObject = new GameObject(originalRenderer.gameObject.name + cloneObjectSuffix, typeof(SpriteRenderer));
            cloneObject.transform.SetParent(atlasRootObject.transform, false);
            cloneObject.transform.SetPositionAndRotation(originalRenderer.transform.position, originalRenderer.transform.rotation);
            cloneObject.transform.localScale = originalRenderer.transform.lossyScale;

            var cloneRenderer = cloneObject.GetComponent<SpriteRenderer>();
            CopyRendererSettings(originalRenderer, cloneRenderer, cloneSprite);
            destinationRenderers.Add(cloneRenderer);
        }

        if (destinationRenderers.Count == 0)
        {
            lastSetupError = "Runtime atlas clones could not be created.";
            return false;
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
        headerText.rectTransform.offsetMin = new Vector2(24f, -132f);
        headerText.rectTransform.offsetMax = new Vector2(-404f, -20f);

        metricsText = CreateText("Metrics", canvas.transform, font, TextAnchor.LowerLeft, 20);
        metricsText.rectTransform.anchorMin = new Vector2(0f, 0f);
        metricsText.rectTransform.anchorMax = new Vector2(1f, 0f);
        metricsText.rectTransform.pivot = new Vector2(0.5f, 0f);
        metricsText.rectTransform.offsetMin = new Vector2(24f, 20f);
        metricsText.rectTransform.offsetMax = new Vector2(-24f, 230f);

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
                CycleMode();
                return;
            }

            if (keyboard.digit1Key.wasPressedThisFrame || keyboard.numpad1Key.wasPressedThisFrame)
            {
                SetMode(ViewMode.OriginalScene);
                return;
            }

            if (keyboard.digit2Key.wasPressedThisFrame || keyboard.numpad2Key.wasPressedThisFrame)
            {
                ActivatePreparedAtlasMode();
                return;
            }

            if (keyboard.digit3Key.wasPressedThisFrame || keyboard.numpad3Key.wasPressedThisFrame)
            {
                ActivateExpandedAtlasMode();
                return;
            }
        }
#endif

#if ENABLE_LEGACY_INPUT_MANAGER
        if (Input.GetKeyDown(KeyCode.Tab) || Input.GetKeyDown(KeyCode.Space))
        {
            CycleMode();
        }
        else if (Input.GetKeyDown(KeyCode.Alpha1))
        {
            SetMode(ViewMode.OriginalScene);
        }
        else if (Input.GetKeyDown(KeyCode.Alpha2))
        {
            ActivatePreparedAtlasMode();
        }
        else if (Input.GetKeyDown(KeyCode.Alpha3))
        {
            ActivateExpandedAtlasMode();
        }
#endif
    }

    private void CycleMode()
    {
        switch (currentMode)
        {
            case ViewMode.OriginalScene:
                ActivatePreparedAtlasMode();
                break;
            case ViewMode.PreparedPartialAtlas:
                ActivateExpandedAtlasMode();
                break;
            default:
                SetMode(ViewMode.OriginalScene);
                break;
        }
    }

    private void ActivatePreparedAtlasMode()
    {
        if (!preparedAtlasGenerated && !BuildPreparedAtlasVisualization())
        {
            Debug.LogError("[Simple2DPlatformerRuntimeAtlasDemo] " + lastSetupError, this);
            RefreshTexts();
            return;
        }

        SetMode(ViewMode.PreparedPartialAtlas);
        RefreshTexts();
    }

    private void ActivateExpandedAtlasMode()
    {
        if (!expandedAtlasGenerated && !BuildExpandedAtlasVisualization())
        {
            Debug.LogError("[Simple2DPlatformerRuntimeAtlasDemo] " + lastSetupError, this);
            RefreshTexts();
            return;
        }

        SetMode(ViewMode.ExpandedRuntimeAtlas);
        RefreshTexts();
    }

    private void SetMode(ViewMode mode)
    {
        currentMode = mode;

        SetOriginalRenderersEnabled(true);

        if (preparedAtlasRoot != null)
        {
            preparedAtlasRoot.SetActive(false);
        }

        if (expandedAtlasRoot != null)
        {
            expandedAtlasRoot.SetActive(false);
        }

        if (mode == ViewMode.PreparedPartialAtlas)
        {
            SetRendererEnabled(preparedTargetOriginalRenderers, false);
            if (preparedAtlasRoot != null)
            {
                preparedAtlasRoot.SetActive(true);
            }
        }
        else if (mode == ViewMode.ExpandedRuntimeAtlas)
        {
            SetRendererEnabled(mergedTargetOriginalRenderers, false);
            if (expandedAtlasRoot != null)
            {
                expandedAtlasRoot.SetActive(true);
            }
        }
    }

    private void RefreshTexts()
    {
        EnsureProfilers();

        headerText.text =
            "Simple 2D Platformer BE2 Runtime SpriteAtlas Append Demo\n" +
            "1: original  2: prepared partial atlas  3: expanded runtime atlas  Tab/Space: cycle\n" +
            $"Scene renderers: {originalRenderers.Count}  Prepared targets: {preparedTargetOriginalRenderers.Count}  Append targets: {appendTargetOriginalRenderers.Count}\n" +
            $"Scene unique sprites: {uniqueSceneSpriteCount}  Merged atlas scope: {mergedTargetUniqueSpriteCount} sprites / {mergedTargetSourceTextureCount} sheets";

        var previewTexture = GetPreviewTexture();
        var previewTextureLabel = previewTexture != null
            ? $"{previewTexture.width}x{previewTexture.height}"
            : "not generated";

        if (atlasPreviewImage != null)
        {
            atlasPreviewImage.texture = previewTexture;
            atlasPreviewImage.color = previewTexture != null ? Color.white : new Color(1f, 1f, 1f, 0f);
        }

        if (atlasPreviewFitter != null)
        {
            atlasPreviewFitter.aspectRatio = previewTexture != null && previewTexture.height > 0
                ? (float)previewTexture.width / previewTexture.height
                : 1f;
        }

        if (atlasPreviewText != null)
        {
            atlasPreviewText.text = BuildPreviewText(previewTextureLabel);
        }

        if (generatePreparedAtlasButton != null)
        {
            generatePreparedAtlasButton.interactable = !preparedAtlasGenerated;
        }

        if (generatePreparedAtlasButtonText != null)
        {
            generatePreparedAtlasButtonText.text = preparedAtlasGenerated ? "Prepared Atlas Ready" : "Generate Prepared Atlas";
        }

        if (generateExpandedAtlasButton != null)
        {
            generateExpandedAtlasButton.interactable = !expandedAtlasGenerated;
        }

        if (generateExpandedAtlasButtonText != null)
        {
            generateExpandedAtlasButtonText.text = expandedAtlasGenerated ? "Expanded Atlas Ready" : "Generate Expanded Atlas";
        }

        if (currentMode == ViewMode.OriginalScene)
        {
            metricsText.text =
                "Mode: Original Demo scene\n" +
                $"Prepared-atlas targets: {preparedTargetOriginalRenderers.Count} renderers / {preparedTargetUniqueSpriteCount} sprites / {preparedTargetSourceTextureCount} sheets\n" +
                $"Runtime-append targets: {appendTargetOriginalRenderers.Count} renderers / {appendTargetUniqueSpriteCount} sprites / {appendTargetSourceTextureCount} sheets\n" +
                $"Merged-atlas scope: {mergedTargetOriginalRenderers.Count} renderers / {mergedTargetUniqueSpriteCount} sprites / {mergedTargetSourceTextureCount} sheets\n" +
                $"Prepared atlas status: {(preparedAtlasGenerated ? "ready" : "not generated")}\n" +
                $"Expanded atlas status: {(expandedAtlasGenerated ? "ready" : "not generated")}\n" +
                "Render path: all SpriteRenderers sample original textures directly\n" +
                "Expected batching: split by texture sheet/material\n" +
                $"Frame time (smoothed): {smoothedFrameMs:F2} ms\n" +
                $"{FormatRecorder("Batches", batchesRecorder, "batches")}\n" +
                $"{FormatRecorder("Draw Calls", drawCallsRecorder, "drawCalls")}\n" +
                $"{FormatRecorder("SetPass", setPassRecorder, "setPassCalls")}\n" +
                $"Prepared atlas tag: {preparedAtlasTag}\n" +
                $"Expanded atlas tag: {expandedAtlasTag}";
            return;
        }

        if (currentMode == ViewMode.PreparedPartialAtlas)
        {
            metricsText.text =
                "Mode: Prepared partial atlas\n" +
                $"Prepared atlas renderers: {preparedAtlasRenderers.Count}\n" +
                $"Prepared atlas sprites: {preparedTargetUniqueSpriteCount}  Source texture sheets collapsed: {preparedTargetSourceTextureCount}\n" +
                $"Prepared atlas pages: {preparedAtlasPageCount}  Atlas texture size: {GetTextureLabel(preparedAtlasTexture)}\n" +
                $"Original renderers kept direct: {originalRenderers.Count - preparedTargetOriginalRenderers.Count}\n" +
                "Render path: only the preselected Showcase group is remapped to one prepared atlas page\n" +
                "Use this as the 'already atlased' baseline before appending more images at runtime\n" +
                $"Frame time (smoothed): {smoothedFrameMs:F2} ms\n" +
                $"{FormatRecorder("Batches", batchesRecorder, "batches")}\n" +
                $"{FormatRecorder("Draw Calls", drawCallsRecorder, "drawCalls")}\n" +
                $"{FormatRecorder("SetPass", setPassRecorder, "setPassCalls")}\n" +
                $"Prepared atlas tag: {preparedAtlasTag}";
            return;
        }

        metricsText.text =
            "Mode: Expanded runtime atlas\n" +
            $"Expanded atlas renderers: {expandedAtlasRenderers.Count}\n" +
            $"Merged target scope: {mergedTargetOriginalRenderers.Count} renderers / {mergedTargetUniqueSpriteCount} sprites / {mergedTargetSourceTextureCount} sheets\n" +
            $"Prepared scope kept inside merge: {preparedTargetOriginalRenderers.Count} renderers  Appended now: {appendTargetOriginalRenderers.Count} renderers\n" +
            $"Expanded atlas pages: {expandedAtlasPageCount}  Atlas texture size: {GetTextureLabel(expandedAtlasTexture)}\n" +
            "Render path: prepared targets + appended Gem Showcase targets are remapped to one new runtime atlas page\n" +
            "Note: the demo verifies 'append' by rebuilding a merged runtime atlas, not by mutating the prepared atlas asset in place\n" +
            $"Frame time (smoothed): {smoothedFrameMs:F2} ms\n" +
            $"{FormatRecorder("Batches", batchesRecorder, "batches")}\n" +
            $"{FormatRecorder("Draw Calls", drawCallsRecorder, "drawCalls")}\n" +
            $"{FormatRecorder("SetPass", setPassRecorder, "setPassCalls")}\n" +
            $"Expanded atlas tag: {expandedAtlasTag}";
    }

    private string BuildPreviewText(string previewTextureLabel)
    {
        if (currentMode == ViewMode.ExpandedRuntimeAtlas && expandedAtlasGenerated)
        {
            return "Expanded Runtime Atlas Preview\n" +
                   $"{previewTextureLabel}  merged prepared+append targets\n" +
                   "Active draw mode: expanded runtime atlas";
        }

        if (currentMode == ViewMode.PreparedPartialAtlas && preparedAtlasGenerated)
        {
            return "Prepared Partial Atlas Preview\n" +
                   $"{previewTextureLabel}  existing-atlas assumption\n" +
                   "Active draw mode: partial prepared atlas";
        }

        if (expandedAtlasGenerated)
        {
            return "Expanded Runtime Atlas Preview\n" +
                   $"{GetTextureLabel(expandedAtlasTexture)}  merged prepared+append targets\n" +
                   "Press 3 to render with the expanded atlas.";
        }

        if (preparedAtlasGenerated)
        {
            return "Prepared Partial Atlas Preview\n" +
                   $"{GetTextureLabel(preparedAtlasTexture)}  existing-atlas assumption\n" +
                   "Press 2 to render with the prepared partial atlas.";
        }

        return "Atlas Preview\n" +
               "Prepared atlas: not generated\n" +
               "Expanded atlas: not generated\n" +
               "Use the buttons or keys 2 / 3 to generate.";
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
        // Atlas の段階ごとの差をその場で確認できるよう、生成ボタンと preview パネルをまとめる。
        var panel = new GameObject("AtlasPreviewPanel", typeof(RectTransform), typeof(Image));
        panel.transform.SetParent(parent, false);

        var panelRect = panel.GetComponent<RectTransform>();
        panelRect.anchorMin = new Vector2(1f, 1f);
        panelRect.anchorMax = new Vector2(1f, 1f);
        panelRect.pivot = new Vector2(1f, 1f);
        panelRect.anchoredPosition = new Vector2(-24f, -24f);
        panelRect.sizeDelta = new Vector2(360f, 420f);

        var panelImage = panel.GetComponent<Image>();
        panelImage.color = new Color(0.04f, 0.05f, 0.08f, 0.86f);

        CreateActionButton(
            "GeneratePreparedAtlasButton",
            panel.transform,
            font,
            new Vector2(16f, -52f),
            new Vector2(-16f, -16f),
            "Generate Prepared Atlas",
            ActivatePreparedAtlasMode,
            out generatePreparedAtlasButton,
            out generatePreparedAtlasButtonText);

        CreateActionButton(
            "GenerateExpandedAtlasButton",
            panel.transform,
            font,
            new Vector2(16f, -96f),
            new Vector2(-16f, -60f),
            "Generate Expanded Atlas",
            ActivateExpandedAtlasMode,
            out generateExpandedAtlasButton,
            out generateExpandedAtlasButtonText);

        atlasPreviewText = CreateText("AtlasPreviewText", panel.transform, font, TextAnchor.UpperLeft, 18);
        atlasPreviewText.rectTransform.anchorMin = new Vector2(0f, 1f);
        atlasPreviewText.rectTransform.anchorMax = new Vector2(1f, 1f);
        atlasPreviewText.rectTransform.pivot = new Vector2(0.5f, 1f);
        atlasPreviewText.rectTransform.offsetMin = new Vector2(16f, -184f);
        atlasPreviewText.rectTransform.offsetMax = new Vector2(-16f, -112f);

        var frame = new GameObject("AtlasPreviewFrame", typeof(RectTransform), typeof(Image));
        frame.transform.SetParent(panel.transform, false);

        var frameRect = frame.GetComponent<RectTransform>();
        frameRect.anchorMin = new Vector2(0f, 0f);
        frameRect.anchorMax = new Vector2(1f, 1f);
        frameRect.offsetMin = new Vector2(16f, 16f);
        frameRect.offsetMax = new Vector2(-16f, -196f);

        var frameImage = frame.GetComponent<Image>();
        frameImage.color = new Color(1f, 1f, 1f, 0.08f);

        var preview = new GameObject("AtlasPreviewImage", typeof(RectTransform), typeof(RawImage), typeof(AspectRatioFitter));
        preview.transform.SetParent(frame.transform, false);

        var previewRect = preview.GetComponent<RectTransform>();
        Stretch(previewRect);

        atlasPreviewImage = preview.GetComponent<RawImage>();
        atlasPreviewImage.texture = null;
        atlasPreviewImage.color = new Color(1f, 1f, 1f, 0f);

        atlasPreviewFitter = preview.GetComponent<AspectRatioFitter>();
        atlasPreviewFitter.aspectMode = AspectRatioFitter.AspectMode.FitInParent;
        atlasPreviewFitter.aspectRatio = 1f;
    }

    private static void CreateActionButton(
        string objectName,
        Transform parent,
        Font font,
        Vector2 offsetMin,
        Vector2 offsetMax,
        string initialLabel,
        UnityEngine.Events.UnityAction onClick,
        out Button button,
        out Text buttonText)
    {
        var buttonObject = new GameObject(objectName, typeof(RectTransform), typeof(Image), typeof(Button));
        buttonObject.transform.SetParent(parent, false);

        var buttonRect = buttonObject.GetComponent<RectTransform>();
        buttonRect.anchorMin = new Vector2(0f, 1f);
        buttonRect.anchorMax = new Vector2(1f, 1f);
        buttonRect.pivot = new Vector2(0.5f, 1f);
        buttonRect.offsetMin = offsetMin;
        buttonRect.offsetMax = offsetMax;

        var buttonImage = buttonObject.GetComponent<Image>();
        buttonImage.color = new Color(0.19f, 0.44f, 0.78f, 0.96f);

        button = buttonObject.GetComponent<Button>();
        button.targetGraphic = buttonImage;
        button.onClick.AddListener(onClick);

        buttonText = CreateText(objectName + "Text", buttonObject.transform, font, TextAnchor.MiddleCenter, 18);
        Stretch(buttonText.rectTransform);
        buttonText.text = initialLabel;
    }

    private Texture2D CreateRuntimeSpriteAtlas(string atlasTag, Sprite[] sprites, out int atlasPageCount)
    {
        atlasPageCount = 0;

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
            atlasPageCount = 1;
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

    private static void TrackSpriteUsage(SpriteRenderer renderer, HashSet<string> spriteIds, HashSet<string> textureIds)
    {
        if (renderer == null || renderer.sprite == null)
        {
            return;
        }

        spriteIds.Add(renderer.sprite.GetEntityId().ToString());
        textureIds.Add(renderer.sprite.texture.GetEntityId().ToString());
    }

    private Transform FindAppendTargetRoot()
    {
        var showcase = FindFirstObjectByType<Simple2DPlatformerGemShowcase>();
        if (showcase != null)
        {
            return showcase.transform;
        }

        if (string.IsNullOrEmpty(runtimeAppendRootName))
        {
            return null;
        }

        var sceneTransforms = FindObjectsByType<Transform>(FindObjectsInactive.Exclude);
        for (var index = 0; index < sceneTransforms.Length; index++)
        {
            var sceneTransform = sceneTransforms[index];
            if (sceneTransform != null &&
                string.Equals(sceneTransform.name, runtimeAppendRootName, StringComparison.Ordinal))
            {
                return sceneTransform;
            }
        }

        return null;
    }

    private bool IsPreparedTargetRenderer(SpriteRenderer renderer, Transform appendRoot)
    {
        if (renderer == null)
        {
            return false;
        }

        if (appendRoot != null && renderer.transform.IsChildOf(appendRoot))
        {
            return false;
        }

        return !string.IsNullOrEmpty(preparedRendererNamePrefix) &&
               renderer.gameObject.name.StartsWith(preparedRendererNamePrefix, StringComparison.Ordinal);
    }

    private bool IsAppendTargetRenderer(SpriteRenderer renderer, Transform appendRoot)
    {
        return renderer != null &&
               appendRoot != null &&
               renderer.transform.IsChildOf(appendRoot);
    }

    private void SetOriginalRenderersEnabled(bool enabled)
    {
        SetRendererEnabled(originalRenderers, enabled);
    }

    private static void SetRendererEnabled(List<SpriteRenderer> renderers, bool enabled)
    {
        for (var index = 0; index < renderers.Count; index++)
        {
            var renderer = renderers[index];
            if (renderer != null)
            {
                renderer.enabled = enabled;
            }
        }
    }

    private Texture2D GetPreviewTexture()
    {
        if (currentMode == ViewMode.ExpandedRuntimeAtlas && expandedAtlasGenerated)
        {
            return expandedAtlasTexture;
        }

        if (currentMode == ViewMode.PreparedPartialAtlas && preparedAtlasGenerated)
        {
            return preparedAtlasTexture;
        }

        if (expandedAtlasGenerated)
        {
            return expandedAtlasTexture;
        }

        if (preparedAtlasGenerated)
        {
            return preparedAtlasTexture;
        }

        return null;
    }

    private static string GetTextureLabel(Texture2D texture)
    {
        return texture != null ? $"{texture.width}x{texture.height}" : "not generated";
    }
}
