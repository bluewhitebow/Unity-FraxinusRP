using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace Fraxinus.GPUBatcher
{
    public partial class GPUBatcherRenderer
    {
        private void InitializeBRG()
        {
            _brg = new BatchRendererGroup(OnPerformCulling, IntPtr.Zero);

            _brg.SetEnabledViewTypes(new BatchCullingViewType[] {
                BatchCullingViewType.Camera,
                BatchCullingViewType.Light,
#if UNITY_EDITOR
                BatchCullingViewType.Picking,
                BatchCullingViewType.SelectionOutline,
#endif
            });

#if UNITY_EDITOR
            var pickingShader = _config.pickingShader;
            if (pickingShader != null)
            {
                _pickingMaterial = new Material(pickingShader);
                _pickingMaterial.hideFlags = HideFlags.HideAndDontSave;
                _brg.SetPickingMaterial(_pickingMaterial);
            }
#endif
        }
    }
}
