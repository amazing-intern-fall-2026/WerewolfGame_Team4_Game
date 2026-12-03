using UnityEngine;

public class NetworkManagerPersistent : MonoBehaviour
{
    private static NetworkManagerPersistent instance;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStaticState()
    {
        instance = null;
    }

    private void Awake()
    {
        if (instance != null && instance != this)
        {
            Debug.LogWarning($"[NetworkManagerPersistent] Phát hiện NetworkManager trùng lặp trên '{gameObject.name}', tự động hủy bản mới để giữ singleton.");
            Destroy(gameObject);
            return;
        }

        instance = this;
        DontDestroyOnLoad(gameObject);
    }

    private void OnDestroy()
    {
        if (instance == this)
        {
            instance = null;
        }
    }
}