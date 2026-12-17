namespace ToonReader;

/// <summary>一格在给定视口下的显示几何。普通格沿用"高不超过 85% 屏高"的 contain；
/// 只有满足 <see cref="LongPanelLayout"/> 条件的极细长格才适度放大并可纵向滚动。</summary>
public readonly record struct LongPanelMetrics(
    bool IsLong,
    float RegularScale,
    float RegularWidth,
    float RegularHeight,
    float Scale,
    float Width,
    float Height,
    float MaxScroll);

/// <summary>
/// 超长条漫格的通用判定与尺寸计算（不依赖任何具体图片、颜色或固定像素）。
///
/// 分格原先"整格按 85% 屏高 contain"会把又高又窄的条漫格缩成很细的一条。但中度纵向格
/// 按原方式仍看得清，保持整格同屏更连贯，因此这里只照顾同时满足以下条件的格：
/// 1. 格子本身极端细长（高宽比 ≥ 4:1）；
/// 2. 在当前窗口按 85% 屏高完整显示时，宽度不超过窗口的 15%；
/// 3. 适度放大后能把宽度放大到原来的 1.2 倍以上，且内容高度至少为 1.25 个视口高；
/// 4. 放大后内容高度不超过 2.75 个视口高（空格每下滚 0.92 屏，PgDn 每下滚 1 屏，
///    所以从格首最多两次翻屏键即可看到格尾，不会把超长格放得过大）。
/// 候选缩放取"铺满窗口宽度（最多到源像素的 1.5 倍）"与"高度不超过 2.75 屏"二者较小值，
/// 并不强求铺满窗口；其余情况继续走原算法，坐标和像素完全不变。
/// </summary>
public static class LongPanelLayout
{
    public const float NormalHeightRatio = 0.85f;
    public const float MaxUpscale = 1.5f;
    public const float MinAspect = 4.0f;
    public const float MaxRegularWidthFraction = 0.15f;
    public const float MinScaleGain = 1.2f;
    public const float MinViewportSpan = 1.25f;
    public const float MaxViewportSpan = 2.75f;

    public static LongPanelMetrics Measure(float sourceW, float sourceH, float viewW, float viewH)
    {
        if (!(sourceW > 0f && sourceH > 0f && viewW > 0f && viewH > 0f)
            || !float.IsFinite(sourceW) || !float.IsFinite(sourceH)
            || !float.IsFinite(viewW) || !float.IsFinite(viewH))
            return default;

        float fitByWidth = viewW / sourceW;
        float fitByHeight = viewH * NormalHeightRatio / sourceH;
        float regularScale = MathF.Min(MathF.Min(fitByWidth, fitByHeight), MaxUpscale);
        float widthScale = MathF.Min(fitByWidth, MaxUpscale);
        float regularW = sourceW * regularScale;
        float regularH = sourceH * regularScale;
        // 内容高度预算是上限而不是目标：宽度或源像素上限更紧时仍取 widthScale，不为了“用满”预算而放大。
        float candidateScale = MathF.Min(widthScale, viewH * MaxViewportSpan / sourceH);
        float candidateH = sourceH * candidateScale;

        bool isLong = sourceH / sourceW >= MinAspect
            && regularW <= viewW * MaxRegularWidthFraction + 0.01f
            && candidateScale + 0.00001f >= regularScale * MinScaleGain
            && candidateH + 0.01f >= viewH * MinViewportSpan;

        float scale = isLong ? candidateScale : regularScale;
        float width = sourceW * scale;
        float height = sourceH * scale;
        return new LongPanelMetrics(
            isLong,
            regularScale,
            regularW,
            regularH,
            scale,
            width,
            height,
            isLong ? MathF.Max(0f, height - viewH) : 0f);
    }
}
