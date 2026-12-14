using Borealis.Shaders;
using Borealis.Vulkan;

namespace Borealis.Backend;

/// <summary>Material values and GPU resources used by immediate shader drawing.</summary>
public interface IDrawingMaterial
{
	/// <summary>The material name used in diagnostics.</summary>
	string Name { get; }
	/// <summary>The compiled shader.</summary>
	ShaderFile Shader { get; }
	/// <summary>Changes when any material input changes.</summary>
	int Version { get; }
	/// <summary>Changes when descriptor or pipeline inputs change.</summary>
	int LayoutVersion { get; }
	/// <summary>Changes when constant values change.</summary>
	int ValuesVersion { get; }
	/// <summary>The shader version this material targets.</summary>
	int ShaderVersion { get; }
	/// <summary>Feature values in shader feature order.</summary>
	int[] Features { get; }
	/// <summary>Whether the owner has released this material.</summary>
	bool LetGo { get; }
	/// <summary>Records use of a material whose owner has released it.</summary>
	void Drawn();
	/// <summary>A material constant, or null for the shader default.</summary>
	float[] Value( string variable );
	/// <summary>A texture used for dimension constants, or null when absent.</summary>
	TextureHandle? Texture( string variable );
	/// <summary>The texture binding or a correctly shaped placeholder.</summary>
	Binding TextureBinding( Device gpu, ShaderDefaults defaults, in ShaderResource resource, bool immediate );
}

/// <summary>Depth requirements of geometry supplied by a host shader system.</summary>
public interface IGeometryShader
{
	/// <summary>Whether the shader reads depth.</summary>
	bool DepthTest { get; }
	/// <summary>Whether the shader writes depth.</summary>
	bool DepthWrite { get; }
}

/// <summary>Draws geometry supplied by a host shader system, such as scene surface shaders.</summary>
public interface IGeometryDrawer
{
	/// <summary>Releases references to a completed pass.</summary>
	void ReleasePass();
	/// <summary>Records a draw, returning false when its shader is unavailable.</summary>
	bool Draw( CommandList list, IGeometryShader material, ShaderAttributes attributes, Format color, Format depth, int samples, in GeometryDraw draw, System.Numerics.Vector4 viewport, string mode );
	/// <summary>Whether omitting the instance stream could change the draw.</summary>
	bool ReadsInstanceIndex( IGeometryShader material, ShaderAttributes attributes, Format color, string mode );
}

/// <summary>Applies a host's stencil override to a graphics pipeline.</summary>
public delegate void ApplyStencil( ref GraphicsPipelineInfo info, int stencil );

/// <summary>Optional services provided by a scene renderer to immediate drawing.</summary>
public interface IShaderDrawerHost
{
	/// <summary>The graphics device.</summary>
	Device Gpu { get; }
	/// <summary>The shader library.</summary>
	ShaderLibrary Shaders { get; }
	/// <summary>Resources bound when no value is supplied.</summary>
	ShaderDefaults Defaults { get; }
	/// <summary>Configures shared material caches and host geometry drawing.</summary>
	void ConfigureDrawer( ShaderDrawer drawer );
	/// <summary>Whether the current draw recurs every frame.</summary>
	bool RedrawnEveryFrame { get; }
	/// <summary>A ready tools override, or zero.</summary>
	int ReadyToolsPass( int tools );
	/// <summary>Applies the selected tools override.</summary>
	void ApplyToolsPass( ref GraphicsPipelineInfo info, ShaderVariant variant, int tools );
	/// <summary>The host's stencil pipeline override.</summary>
	ApplyStencil ApplyOverlayStencil { get; }
	/// <summary>Whether the host stencil override writes the depth attachment.</summary>
	bool StencilWritesDepth( int stencil );
	/// <summary>Whether the host stencil override reads the depth attachment.</summary>
	bool StencilReadsDepth( int stencil );
	/// <summary>Sets the dynamic stencil reference.</summary>
	void SetStencilReference( CommandList list, Format depth, int stencil, ShaderPipelineState state );
	/// <summary>The optional draw marker.</summary>
	string DrawMarker( ShaderVariant variant );
	/// <summary>Validates host-defined constant buffers.</summary>
	void CheckConstantSize( ShaderStage stage, string name, int bytes );
	/// <summary>Records a texture transition for host diagnostics.</summary>
	void TextureTransition( CommandList list, TextureHandle texture, ImageLayout layout, bool barrier );
	/// <summary>Creates a pipeline with host profiling.</summary>
	PipelineHandle CreateGraphicsPipeline( in GraphicsPipelineInfo info );
}
