using UnityEditor;

namespace Fraxinus.GPUBatcher.Editor
{
    // Saved editor layouts refer to this EditorWindow by its original MonoScript GUID.
    // Let Unity restore the tab, then retire it after the layout has finished loading.
    internal sealed class GPUBatcherRendererWindow : EditorWindow
    {
        // OnEnable also runs on deserialized windows that do not have a host yet.
        private void CreateGUI()
        {
            EditorApplication.delayCall += CloseRestoredWindow;
        }

        private void OnDisable()
        {
            EditorApplication.delayCall -= CloseRestoredWindow;
        }

        private void CloseRestoredWindow()
        {
            if (this && rootVisualElement.panel != null) Close();
        }
    }
}
