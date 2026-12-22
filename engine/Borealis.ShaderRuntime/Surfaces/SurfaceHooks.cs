namespace Borealis.Slang;

/// <summary>
/// The hooks a surface's struct declares, as the compiler found them on its type (<see cref="CompiledShader.Hooks"/>), and
/// what follows from them for the passes.
/// </summary>
[Flags]
public enum SurfaceHooks
{
	/// <summary>Only <c>Evaluate</c>: the engine's vertex stage, lighting and passes.</summary>
	None = 0,

	/// <summary>Its own interpolants (<c>typealias Varyings</c>).</summary>
	Varyings = 1 << 0,

	/// <summary>Its vertex stage moves vertices (<c>Displace</c>, or a <c>Vertex</c> that moves them): no positions-only depth.</summary>
	Displaces = 1 << 1,

	/// <summary><c>Light</c>: a term per light, in the light loop.</summary>
	Light = 1 << 2,

	/// <summary><c>SunLight</c>: a term for the sun, outside the light loop.</summary>
	SunLight = 1 << 3,

	/// <summary><c>Composite</c>: works on the lit colour.</summary>
	Composite = 1 << 4,

	/// <summary><c>Vertex</c>: works on the vertex in world space.</summary>
	Vertex = 1 << 5,

	/// <summary><c>ShadeLayers</c>: lights its own layers in forward.</summary>
	ShadeLayers = 1 << 6,

	/// <summary><c>BuildVertex</c>: owns its vertex stage and places its vertices.</summary>
	VertexStage = 1 << 7,

	/// <summary><c>Shade</c>: shades itself whole in forward.</summary>
	Shade = 1 << 8,

	/// <summary><c>ShadowOpacity</c>: a dithered depth pass of its own.</summary>
	ShadowOpacity = 1 << 9,

	/// <summary><c>Displace</c>: moves vertices in object space.</summary>
	Displace = 1 << 10,
}
