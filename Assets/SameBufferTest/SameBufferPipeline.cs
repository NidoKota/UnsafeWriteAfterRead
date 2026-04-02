using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Experimental.Rendering;

public class SameBufferPipeline : RenderPipeline
{
    SameBufferPipelineAsset _asset;
    Material _tintMaterial;
    RenderGraph _renderGraph;
    Mesh _quad;

    public SameBufferPipeline(SameBufferPipelineAsset asset)
    {
        _asset = asset;
        Shader shader = Shader.Find("Hidden/SameBufferTest/TintBlit");
        _tintMaterial = CoreUtils.CreateEngineMaterial(shader);
        _renderGraph = new RenderGraph("SameBufferTestGraph");
        _quad = BuildQuad();
    }

    protected override void Render(ScriptableRenderContext context, List<Camera> cameras)
    {
        for (int i = 0; i < cameras.Count; i++)
        {
            RenderCamera(context, cameras[i]);
        }
    }

    protected override void Render(ScriptableRenderContext context, Camera[] cameras)
    {
        foreach (Camera camera in cameras)
        {
            RenderCamera(context, camera);
        }
    }

    class PassData
    {
        public TextureHandle src;
        public TextureHandle dst;
        public Material material;
        public Color tintColor;
        public Mesh quad;
    }

    // 3秒ごとに切り替え
    // 2パス -> 1パス -> 2パス...で切り替わる
    bool UseUnsafe => ((int)(Time.time / 3f) % 2) == 1;

    void RenderCamera(ScriptableRenderContext context, Camera camera)
    {
        if (_tintMaterial == null) return;

        camera.TryGetCullingParameters(out ScriptableCullingParameters cullingParams);
        context.Cull(ref cullingParams);
        context.SetupCameraProperties(camera);

        CommandBuffer cmd = CommandBufferPool.Get("SameBufferPipeline");

        int w = camera.pixelWidth;
        int h = camera.pixelHeight;

        _renderGraph.BeginRecording(new RenderGraphParameters
        {
            executionName = camera.name,
            commandBuffer = cmd,
            scriptableRenderContext = context,
            currentFrameIndex = Time.frameCount,
        });

        TextureHandle backBuffer = _renderGraph.ImportBackbuffer(BuiltinRenderTextureType.CameraTarget,
            new RenderTargetInfo
            {
                width = w, 
                height = h,
                volumeDepth = 1, 
                msaaSamples = 1,
                format = GraphicsFormat.R8G8B8A8_SRGB,
            });

        TextureHandle rt = _renderGraph.CreateTexture(new TextureDesc(w, h)
        {
            colorFormat = GraphicsFormat.R8G8B8A8_SRGB,
            clearBuffer = true,
            clearColor = Color.green,
            name = "SameBufferRT",
        });

        // クリア
        {
            using IRasterRenderGraphBuilder builder = _renderGraph.AddRasterRenderPass<PassData>("1_Clear_Green", out _);
            builder.SetRenderAttachment(rt, 0);
            builder.AllowPassCulling(false);
            builder.SetRenderFunc(static (PassData _, RasterGraphContext __) => { });
        }

        if (UseUnsafe)
        {
            // 1パスでWriteAfterRead (モバイルでバグる)
            RecordUnsafeSinglePass(rt, backBuffer);
        }
        else
        {
            // 2パスでWriteAfterRead
            TextureHandle tmp = _renderGraph.CreateTexture(new TextureDesc(w, h)
            {
                colorFormat = GraphicsFormat.R8G8B8A8_SRGB,
                clearBuffer = false,
                name = "TempRT",
            });
            RecordSafeTwoPass(rt, tmp, backBuffer);
        }

        _renderGraph.EndRecordingAndExecute();

        context.ExecuteCommandBuffer(cmd);
        cmd.Clear();
        CommandBufferPool.Release(cmd);
        context.Submit();
    }

    void RecordUnsafeSinglePass(TextureHandle rt, TextureHandle backBuffer)
    {
        // 同一テクスチャ Read+Write
        {
            using IUnsafeRenderGraphBuilder builder = _renderGraph.AddUnsafePass<PassData>(
                "2_UNSAFE_SameBuffer_ReadWrite", out PassData passData);

            passData.src = rt;
            passData.material = _tintMaterial;
            passData.tintColor = _asset.tintColor;
            passData.quad = _quad;

            builder.UseTexture(rt, AccessFlags.ReadWrite);
            builder.AllowPassCulling(false);

            builder.SetRenderFunc(static (PassData data, UnsafeGraphContext context) =>
            {
                CommandBuffer nativeCmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                RenderTexture rtObj = data.src;
                nativeCmd.SetViewport(new Rect(0, 0, rtObj.width, rtObj.height));
                nativeCmd.SetRenderTarget(data.src);
                nativeCmd.SetGlobalTexture("_MainTex", data.src);
                nativeCmd.SetGlobalVector("_TintColor", (Vector4)data.tintColor);
                nativeCmd.DrawMesh(data.quad, Matrix4x4.identity, data.material, 0, 0);
            });
        }

        // BackBufferへコピー
        {
            using IUnsafeRenderGraphBuilder builder = _renderGraph.AddUnsafePass<PassData>(
                "3_FinalBlit", out PassData passData);
            passData.src = rt;
            builder.UseTexture(rt, AccessFlags.Read);
            builder.UseTexture(backBuffer, AccessFlags.Write);
            builder.AllowPassCulling(false);
            builder.SetRenderFunc(static (PassData data, UnsafeGraphContext context) =>
            {
                CommandBuffer nativeCmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                nativeCmd.Blit(data.src, BuiltinRenderTextureType.CameraTarget);
            });
        }
    }

    void RecordSafeTwoPass(TextureHandle rt, TextureHandle tmp, TextureHandle backBuffer)
    {
        // rt(Read) → tmp(Write)
        {
            using IUnsafeRenderGraphBuilder builder = _renderGraph.AddUnsafePass<PassData>(
                "2a_SAFE_Read_rt_Write_tmp", out PassData passData);

            passData.src = rt;
            passData.dst = tmp;
            passData.material = _tintMaterial;
            passData.tintColor = _asset.tintColor;
            passData.quad = _quad;

            builder.UseTexture(rt, AccessFlags.Read);
            builder.UseTexture(tmp, AccessFlags.Write);
            builder.AllowPassCulling(false);

            builder.SetRenderFunc(static (PassData data, UnsafeGraphContext context) =>
            {
                CommandBuffer nativeCmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                RenderTexture tmpObj = (RenderTexture)data.dst;
                nativeCmd.SetViewport(new Rect(0, 0, tmpObj.width, tmpObj.height));
                nativeCmd.SetRenderTarget(data.dst);
                nativeCmd.SetGlobalTexture("_MainTex", data.src);
                nativeCmd.SetGlobalVector("_TintColor", (Vector4)data.tintColor);
                nativeCmd.DrawMesh(data.quad, Matrix4x4.identity, data.material, 0, 0);
            });
        }

        // tmp(Read) → backBuffer(Write)コピー
        {
            using IUnsafeRenderGraphBuilder builder = _renderGraph.AddUnsafePass<PassData>(
                "2b_SAFE_CopyToBackBuffer", out PassData passData);
            passData.src = tmp;
            builder.UseTexture(tmp, AccessFlags.Read);
            builder.UseTexture(backBuffer, AccessFlags.Write);
            builder.AllowPassCulling(false);
            builder.SetRenderFunc(static (PassData data, UnsafeGraphContext context) =>
            {
                CommandBuffer nativeCmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                nativeCmd.Blit(data.src, BuiltinRenderTextureType.CameraTarget);
            });
        }
    }

    private static Mesh BuildQuad()
    {
        Mesh m = new Mesh
        {
            name = "FullScreenQuad",
            vertices = new[] 
            {
                new Vector3(-1, -1, 0), new Vector3( 1, -1, 0),
                new Vector3( 1,  1, 0), new Vector3(-1,  1, 0),
            },
            uv = new[] 
            {
                new Vector2(0, 0), new Vector2(1, 0),
                new Vector2(1, 1), new Vector2(0, 1),
            },
            triangles = new[] { 0, 1, 2, 0, 2, 3 }
        };
        m.UploadMeshData(true);
        return m;
    }

    protected override void Dispose(bool disposing)
    {
        CoreUtils.Destroy(_tintMaterial);
        CoreUtils.Destroy(_quad);
        _renderGraph?.Cleanup();
        _renderGraph = null;
    }
}
