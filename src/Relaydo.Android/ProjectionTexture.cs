using System;
using System.Collections.Generic;
using Android.Graphics;
using Android.Opengl;
using Android.Views;
using Java.Nio;
using GL = Android.Opengl.GLES20;
using EGL = Android.Opengl.EGL14;

namespace Relaydo.Android;

/// One MediaProjection texture. Scale on the GPU into the surface of each active
/// encoder. ScreenService serializes these operations and owns this object's lifetime.
/// Detach the context after every operation because RPCs can move between threads.
internal sealed class ProjectionTexture : IDisposable
{
    private const int External = 0x8D65; // GL_TEXTURE_EXTERNAL_OES
    private const int Recordable = 0x3142; // EGL_RECORDABLE_ANDROID
    private readonly EGLDisplay display;
    private readonly EGLConfig config;
    private readonly EGLContext context;
    private readonly EGLSurface scratch;
    private readonly SurfaceTexture texture;
    private readonly Dictionary<Surface,EGLSurface> targets = new();
    private readonly float[] transform = new float[16];
    private readonly FloatBuffer vertices;
    private readonly int matrix;
    private readonly int program;
    private readonly int[] name = new int[1];
    private bool disposed;
    private ProjectionSize inputSize;
    internal Surface Input { get; }

    private static void Require([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool ok)
    {
        if (!ok) throw new InvalidOperationException("GPU не поддерживает вывод проекции на эту поверхность.");
    }

    private static int Shader(int type, string source)
    {
        int shader = GL.GlCreateShader(type);
        GL.GlShaderSource(shader,source);
        GL.GlCompileShader(shader);
        int[] status = new int[1];
        GL.GlGetShaderiv(shader,GL.GlCompileStatus,status,0);
        Require(status[0] != 0);
        return shader;
    }

    internal ProjectionTexture(int width, int height)
    {
        display = EGL.EglGetDisplay(0) ?? throw new InvalidOperationException();
        Require(EGL.EglInitialize(display,null,0,null,0));
        try
        {
            EGLConfig[] configs = new EGLConfig[1];
            int[] count = new int[1];
            int[] attributes = [
                EGL.EglRenderableType, EGL.EglOpenglEs2Bit,
                EGL.EglSurfaceType, EGL.EglPbufferBit | EGL.EglWindowBit,
                EGL.EglRedSize,8, EGL.EglGreenSize,8, EGL.EglBlueSize,8, EGL.EglAlphaSize,8,
                Recordable,1,EGL.EglNone];
            Require(EGL.EglChooseConfig(display,attributes,0,configs,0,1,count,0) && count[0] > 0);
            config = configs[0];
            context = EGL.EglCreateContext(display,config,EGL.EglNoContext,
                [EGL.EglContextClientVersion,2,EGL.EglNone],0)!;
            Require(context != null && !context.Equals(EGL.EglNoContext));
            scratch = EGL.EglCreatePbufferSurface(display,config,[EGL.EglWidth,1,EGL.EglHeight,1,EGL.EglNone],0)!;
            Require(scratch != null && !scratch.Equals(EGL.EglNoSurface));
            Require(EGL.EglMakeCurrent(display,scratch,scratch,context));
            try
            {
                program = GL.GlCreateProgram();
                int vertex = Shader(GL.GlVertexShader, """
                    attribute vec2 position;
                    uniform mat4 matrix;
                    varying vec2 uv;
                    void main() {
                        gl_Position = vec4(position,0.,1.);
                        uv = (matrix * vec4(position * .5 + .5,0.,1.)).xy;
                    }
                    """);
                int fragment = Shader(GL.GlFragmentShader, """
                    #extension GL_OES_EGL_image_external : require
                    precision mediump float;
                    uniform samplerExternalOES screen;
                    varying vec2 uv;
                    void main() { gl_FragColor = texture2D(screen,uv); }
                    """);
                GL.GlAttachShader(program,vertex);
                GL.GlAttachShader(program,fragment);
                GL.GlBindAttribLocation(program,0,"position");
                GL.GlLinkProgram(program);
                GL.GlDeleteShader(vertex);
                GL.GlDeleteShader(fragment);
                GL.GlGetProgramiv(program,GL.GlLinkStatus,count,0);
                Require(count[0] != 0);
                GL.GlUseProgram(program);
                matrix = GL.GlGetUniformLocation(program,"matrix");
                GL.GlUniform1i(GL.GlGetUniformLocation(program,"screen"),0);
                vertices = ByteBuffer.AllocateDirect(32)!.Order(ByteOrder.NativeOrder()!)!.AsFloatBuffer()!;
                vertices.Put(new float[] {-1,-1,1,-1,-1,1,1,1});
                vertices.Position(0);
                GL.GlEnableVertexAttribArray(0);
                GL.GlVertexAttribPointer(0,2,GL.GlFloat,false,0,vertices);
                GL.GlGenTextures(1,name,0);
                GL.GlBindTexture(External,name[0]);
                GL.GlTexParameteri(External,GL.GlTextureMinFilter,GL.GlLinear);
                GL.GlTexParameteri(External,GL.GlTextureMagFilter,GL.GlLinear);
                GL.GlTexParameteri(External,GL.GlTextureWrapS,GL.GlClampToEdge);
                GL.GlTexParameteri(External,GL.GlTextureWrapT,GL.GlClampToEdge);
                Require(GL.GlGetError() == GL.GlNoError);
                texture = new SurfaceTexture(name[0]);
                Resize(new(width,height));
                Input = new Surface(texture);
            }
            finally { Unbind(); }
        }
        catch { Dispose(); throw; }
    }

    private void Unbind() =>
        EGL.EglMakeCurrent(display,EGL.EglNoSurface,EGL.EglNoSurface,EGL.EglNoContext);

    internal void Resize(ProjectionSize size)
    {
        texture.SetDefaultBufferSize(size.Width,size.Height);
        inputSize = size;
    }

    internal void Attach(Surface surface)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        var target = EGL.EglCreateWindowSurface(display,config,surface,[EGL.EglNone],0);
        if (target == null || target.Equals(EGL.EglNoSurface)) throw new InvalidOperationException("Нет поверхности кодировщика.");
        targets.Add(surface,target);
    }

    internal void Detach(Surface surface)
    {
        if (targets.Remove(surface,out var target)) EGL.EglDestroySurface(display,target);
    }

    internal long Draw(Surface surface, int width, int height, long previous = 0)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if (!targets.ContainsKey(surface)) Attach(surface);
        var target = targets[surface];
        Require(EGL.EglMakeCurrent(display,target,target,context));
        try
        {
            texture.UpdateTexImage();
            long timestamp = texture.Timestamp;
            if (timestamp == 0 || timestamp == previous) return previous;
            texture.GetTransformMatrix(transform);
            var viewport = inputSize.Viewport(width,height);
            if (viewport.width != width || viewport.height != height)
            {
                // Buffer contents outside the new viewport might contain a previous frame.
                GL.GlClearColor(0,0,0,1);
                GL.GlClear(GL.GlColorBufferBit);
            }
            GL.GlViewport(viewport.x,viewport.y,viewport.width,viewport.height);
            GL.GlUniformMatrix4fv(matrix,1,false,transform,0);
            GL.GlDrawArrays(GL.GlTriangleStrip,0,4);
            Require(GL.GlGetError() == GL.GlNoError && EGL.EglSwapBuffers(display,target));
            return timestamp;
        }
        finally { Unbind(); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Input?.Release();
        texture?.Release();
        foreach (var target in targets.Values) EGL.EglDestroySurface(display,target);
        targets.Clear();
        if (scratch != null && !scratch.Equals(EGL.EglNoSurface)) EGL.EglDestroySurface(display,scratch);
        if (context != null && !context.Equals(EGL.EglNoContext)) EGL.EglDestroyContext(display,context);
        vertices?.Dispose();
        EGL.EglTerminate(display);
    }
}
