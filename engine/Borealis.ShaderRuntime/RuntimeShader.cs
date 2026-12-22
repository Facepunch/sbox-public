using Borealis.Shaders;
using System.Collections.Generic;

namespace Borealis.ShaderRuntime;

/// <summary>A compiler-produced, source-independent description of a shader and all its executable variants.</summary>
public sealed class RuntimeShader
{
	/// <summary>The shader's diagnostic name.</summary>
	public string Name { get; init; }
	/// <summary>Ready surface or raw passes and material layout; null for a pass module.</summary>
	public Borealis.Slang.CompiledShader Surface { get; init; }
	/// <summary>Whether the engine standard surface can stand in for this module.</summary>
	public bool UsesStandardSurface { get; init; }
	/// <summary>Whether its GPU-driven form reads original draw vertex or instance numbers.</summary>
	public bool GpuDrivenReadsDrawIds { get; init; }
	/// <summary>The passes this shader supports.</summary>
	public ShaderMode[] Modes { get; init; } = [];
	/// <summary>The material features, in shader feature-index order.</summary>
	public ShaderCombo[] Features { get; init; } = [];
	/// <summary>The executable stages and their variant tables.</summary>
	public RuntimeProgram[] Programs { get; init; } = [];
	/// <summary>All attribute and combo names the shader binds.</summary>
	public string[] BindingNames { get; init; } = [];
	/// <summary>Material attributes exported by the shader.</summary>
	public IReadOnlyDictionary<string, bool> BoolAttributes { get; init; } = new Dictionary<string, bool>();
}

/// <summary>One stage's complete precompiled variant table.</summary>
public sealed class RuntimeProgram
{
	/// <summary>The stage.</summary>
	public ShaderProgramType Type { get; init; }
	/// <summary>Public static combos, as exposed by the shader file.</summary>
	public ShaderCombo[] StaticCombos { get; init; } = [];
	/// <summary>Public dynamic combos, as exposed by the shader file.</summary>
	public ShaderCombo[] DynamicCombos { get; init; } = [];
	/// <summary>Ordered inputs to the lookup table, including synthetic feature and device inputs.</summary>
	public RuntimeLookupCombo[] LookupCombos { get; init; } = [];
	/// <summary>Requested inputs mapped to their ready, normalized stages. Rule aliases are emitted by the compiler.</summary>
	public RuntimeVariant[] Variants { get; init; } = [];
}

/// <summary>A lookup input: mode settings override feature/static defaults or dynamic values; all are clamped to range.</summary>
public sealed class RuntimeLookupCombo
{
	/// <summary>The combo name. BOREALIS_NO_VERTEX_WAVES is supplied by device capabilities.</summary>
	public string Name { get; init; }
	/// <summary>The smallest value and default.</summary>
	public int Min { get; init; }
	/// <summary>The greatest value.</summary>
	public int Max { get; init; }
	/// <summary>Whether the value comes from a feature or static default instead of dynamic attributes.</summary>
	public bool Static { get; init; }
	/// <summary>The feature name when this input follows a feature, including synthetic feature inputs.</summary>
	public string Feature { get; init; }
}

/// <summary>A requested combination and its fully resolved executable stage.</summary>
public sealed class RuntimeVariant
{
	/// <summary>Requested values in the program's lookup-input order.</summary>
	public int[] Values { get; init; } = [];
	/// <summary>This optional GPU-driven or generic form cannot execute; use the specific CPU-driven shader.</summary>
	public bool Unavailable { get; init; }
	/// <summary>The stage, or null where this combination has no entry point.</summary>
	public ModuleStage Stage { get; init; }
	/// <summary>Attribute-driven specialization slots for this variant.</summary>
	public RuntimeSpecialization[] Specializations { get; init; } = [];
}

/// <summary>An attribute whose integer bit pattern fills a SPIR-V specialization slot; values are not clamped.</summary>
public readonly record struct RuntimeSpecialization( string Name, uint Id, int Default );
