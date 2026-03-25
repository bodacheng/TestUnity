using System.Collections.Generic;
using UnityEngine;

[ExecuteAlways]
[DefaultExecutionOrder(-100)]
public sealed class Simple2DPlatformerGemShowcase : MonoBehaviour
{
    [SerializeField] private Vector2 startPosition = new Vector2(-3.75f, -3.15f);
    [SerializeField] private Vector2 spacing = new Vector2(1.05f, 1.05f);
    [SerializeField] private int columns = 8;
    [SerializeField] private Vector3 iconScale = new Vector3(0.42f, 0.42f, 1f);
    [SerializeField] private int sortingOrder = -1;
    [SerializeField] private bool frameSceneWithMainCamera = true;
    [SerializeField] private Vector2 cameraCenter = new Vector2(1.35f, -1.85f);
    [SerializeField] private float cameraOrthographicSize = 5.2f;
    [SerializeField] private List<Sprite> gemSprites = new List<Sprite>();

    private bool isRefreshing;

    private void OnEnable()
    {
        RefreshShowcase();
    }

    private void OnValidate()
    {
        RefreshShowcase();
    }

    private void RefreshShowcase()
    {
        if (isRefreshing || !gameObject.scene.IsValid())
        {
            return;
        }

        isRefreshing = true;

        try
        {
            if (NeedsRebuild())
            {
                RebuildChildren();
            }

            FrameSceneCamera();
        }
        finally
        {
            isRefreshing = false;
        }
    }

    private bool NeedsRebuild()
    {
        var safeColumns = Mathf.Max(1, columns);
        var expectedCount = 0;

        for (var index = 0; index < gemSprites.Count; index++)
        {
            if (gemSprites[index] != null)
            {
                expectedCount++;
            }
        }

        if (transform.childCount != expectedCount)
        {
            return true;
        }

        var visibleIndex = 0;

        for (var index = 0; index < gemSprites.Count; index++)
        {
            var sprite = gemSprites[index];
            if (sprite == null)
            {
                continue;
            }

            var row = visibleIndex / safeColumns;
            var column = visibleIndex % safeColumns;
            var expectedPosition = new Vector3(
                startPosition.x + (column * spacing.x),
                startPosition.y - (row * spacing.y),
                0f);
            var child = transform.GetChild(visibleIndex);
            var spriteRenderer = child.GetComponent<SpriteRenderer>();

            if (spriteRenderer == null ||
                spriteRenderer.sprite != sprite ||
                spriteRenderer.sortingOrder != sortingOrder ||
                (child.localPosition - expectedPosition).sqrMagnitude > 0.0001f ||
                (child.localScale - iconScale).sqrMagnitude > 0.0001f)
            {
                return true;
            }

            visibleIndex++;
        }

        return false;
    }

    private void RebuildChildren()
    {
        ClearChildren();

        var safeColumns = Mathf.Max(1, columns);
        var visibleIndex = 0;

        for (var index = 0; index < gemSprites.Count; index++)
        {
            var sprite = gemSprites[index];
            if (sprite == null)
            {
                continue;
            }

            var row = visibleIndex / safeColumns;
            var column = visibleIndex % safeColumns;
            visibleIndex++;

            var child = new GameObject("Gem Showcase " + sprite.name);
            var childTransform = child.transform;
            childTransform.SetParent(transform, false);
            childTransform.localPosition = new Vector3(
                startPosition.x + (column * spacing.x),
                startPosition.y - (row * spacing.y),
                0f);
            childTransform.localScale = iconScale;

            var spriteRenderer = child.AddComponent<SpriteRenderer>();
            spriteRenderer.sprite = sprite;
            spriteRenderer.sortingOrder = sortingOrder;
        }
    }

    private void FrameSceneCamera()
    {
        if (!frameSceneWithMainCamera)
        {
            return;
        }

        var targetCamera = Camera.main;
        if (targetCamera == null)
        {
            targetCamera = FindFirstObjectByType<Camera>();
        }

        if (targetCamera == null || !targetCamera.orthographic)
        {
            return;
        }

        var cameraTransform = targetCamera.transform;
        var position = cameraTransform.position;
        cameraTransform.position = new Vector3(cameraCenter.x, cameraCenter.y, position.z);
        targetCamera.orthographicSize = Mathf.Max(1f, cameraOrthographicSize);
    }

    private void ClearChildren()
    {
        for (var index = transform.childCount - 1; index >= 0; index--)
        {
            var child = transform.GetChild(index).gameObject;

            if (Application.isPlaying)
            {
                Destroy(child);
            }
            else
            {
                DestroyImmediate(child);
            }
        }
    }
}
