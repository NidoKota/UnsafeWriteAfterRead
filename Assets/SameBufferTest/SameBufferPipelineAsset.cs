using UnityEngine;
using UnityEngine.Rendering;

[CreateAssetMenu(menuName = "Rendering/SameBuffer Test Pipeline")]
public class SameBufferPipelineAsset : RenderPipelineAsset<SameBufferPipeline>
{
    public Color tintColor = new Color(1f, 0.5f, 0.5f, 1f);

    protected override RenderPipeline CreatePipeline()
    {
        return new SameBufferPipeline(this);
    }
}
