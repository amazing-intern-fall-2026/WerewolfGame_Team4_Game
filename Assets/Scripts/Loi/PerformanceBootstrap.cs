using UnityEngine;

/// <summary>
/// Tối ưu khung hình (60 FPS, tắt VSync cưỡng bức) và giảm tải đổ bóng 3D không cần thiết trên thiết bị di động/giả lập
/// ngay trước khi scene đầu tiên được nạp.
/// </summary>
public static class PerformanceBootstrap
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void ConfigureRuntimePerformance()
    {
        if (Application.isMobilePlatform)
        {
            int targetQuality = Mathf.Min(QualitySettings.GetQualityLevel(), 2); // Medium hoặc thấp hơn trên Mobile/Android
            if (QualitySettings.GetQualityLevel() != targetQuality)
            {
                QualitySettings.SetQualityLevel(targetQuality, false);
            }
            QualitySettings.shadows = ShadowQuality.Disable;
        }

        QualitySettings.vSyncCount = 0;
        if (Application.targetFrameRate < 60)
        {
            Application.targetFrameRate = 60;
        }
    }
}
