using Borealis.Vulkan;

namespace Borealis.Shaders;

/// <summary>
/// One compiled static combo of a program (<c>CVfxStaticComboData</c>): for each dynamic combo, the variables it sets,
/// where its material constant buffer goes, its shader and (pixel shaders) its render state.
/// </summary>
public sealed class StaticCombo
{
	internal DynamicCombo[] DynamicById;

	/// <summary>The program it belongs to.</summary>
	public ShaderProgram Program { get; }

	/// <summary>Its id.</summary>
	public ulong Id { get; internal set; }

	/// <summary>Every variable any of its dynamic combos uses.</summary>
	public VariableBinding[] Used { get; internal set; }

	/// <summary>Shader attributes it exports (<c>BoolAttribute( translucent, true )</c>...).</summary>
	public ShaderAttribute[] Attributes { get; internal set; }

	/// <summary>Size of the material constant buffer, in bytes; 0 for none.</summary>
	public int ConstantBufferSize { get; internal set; }

	/// <summary>Its distinct shaders; null where a combo has none (a depth-only pixel shader).</summary>
	public ShaderBytecode[] Shaders { get; internal set; }

	/// <summary>The dynamic combos that were compiled.</summary>
	public DynamicCombo[] DynamicCombos { get; internal set; }


	/// <summary>The one static combo of a stage compiled from a module, with its material constant buffer's size.</summary>
	internal StaticCombo( ShaderProgram program, int constantBufferSize )
	{
		Program = program;
		Used = [];
		Attributes = [];
		Shaders = [];
		DynamicCombos = [];
		DynamicById = [];
		ConstantBufferSize = constantBufferSize;
	}


	/// <summary>A dynamic combo by id, or null if rules skipped it.</summary>
	public DynamicCombo Dynamic( ulong id ) => id < (ulong)DynamicById.Length ? DynamicById[id] : null;
}

/// <summary>
/// One compiled dynamic combo of a static combo.
/// </summary>
public sealed class DynamicCombo
{
	/// <summary>Its id.</summary>
	public ulong Id { get; init; }

	/// <summary>Its shader, or null for none (a depth-only pixel shader).</summary>
	public ShaderBytecode Shader { get; init; }

	/// <summary>The variables it reads and where: texture and sampler registers, constant offsets, buffers.</summary>
	public VariableBinding[] Variables { get; init; }

	/// <summary>The material constant buffer's <c>b</c> register and set, or (-1, -1) for none.</summary>
	public (int Slot, int Set) ConstantBuffer { get; init; }

	/// <summary>The vertex inputs it reads, by semantic (vertex shaders).</summary>
	public InputElement[] InputSignature { get; init; }

	/// <summary>Its fixed render state (pixel shaders); parts that are dynamic come from render-state variables.</summary>
	public ShaderRenderState RenderState { get; init; }
}

/// <summary>
/// One shader module (<c>CVfxShaderFileVulkan</c>): SPIR-V, the vertex attribute map, entry point naming and
/// specialization constants. A version 6 reference to a shared module is resolved when it's read.
/// </summary>
public sealed class ShaderBytecode
{
	/// <summary>The SPIR-V.</summary>
	public byte[] Spirv { get; internal init; }

	/// <summary>
	/// Each vertex input location's semantic, <c>usage &lt;&lt; 4 | index</c> (<c>SemanticUsageVulkan_t</c>: position 0,
	/// blend weight 1, blend indices 2, normal 3, psize 4, texcoord 5, tangent 6, binormal 7, positiont 8, color 9).
	/// </summary>
	public byte[] AttributeMap { get; internal init; }

	/// <summary>Entry points are named by stage (<c>MainVs</c>, <c>MainPs</c>...) rather than <c>main</c>.</summary>
	public bool StageEntryNames { get; internal init; }

	/// <summary>Specialization constants to set when making a pipeline.</summary>
	public SpecializationConstant[] Constants { get; internal init; }

	/// <summary>Compute thread group size.</summary>
	public (int X, int Y, int Z) ThreadGroupSize { get; internal init; }

	/// <summary>A required subgroup size, or 0.</summary>
	public int RequiredSubgroupSize { get; internal init; }

	/// <summary>
	/// Append and consume buffers' hidden counters (<c>HiddenUAVCounter_t</c>): the <c>u</c> register of the buffer each
	/// counts, and the counter's own <c>u</c> register, in the buffer's set.
	/// </summary>
	public (int Buffer, int Counter)[] HiddenCounters { get; internal init; } = [];

	/// <summary>The shared module a reference resolved to, so modules can be made once per shared module.</summary>
	public ShaderBytecode Shared { get; internal set; }


	/// <summary>SPIR-V compiled from a module, its entry points named by stage.</summary>
	internal static ShaderBytecode FromModule( ModuleStage stage )
	{
		var module = new ShaderBytecode
		{
			Spirv = stage.Spirv,
			AttributeMap = stage.AttributeMap ?? [],
			StageEntryNames = true,
			Constants = stage.Constants ?? [],
			ThreadGroupSize = stage.ThreadGroupSize,
		};

		module.Shared = module;
		return module;
	}

	internal ShaderBytecode WithConstants( SpecializationConstant[] constants ) => new()
	{
		Spirv = Spirv,
		AttributeMap = AttributeMap,
		StageEntryNames = StageEntryNames,
		Constants = constants,
		ThreadGroupSize = ThreadGroupSize,
		RequiredSubgroupSize = RequiredSubgroupSize,
		HiddenCounters = HiddenCounters,
		Shared = Shared,
	};

	/// <summary>The entry point for a stage.</summary>
	public string EntryPoint( ShaderProgramType stage ) => !StageEntryNames ? "main" : stage switch
	{
		ShaderProgramType.Vertex => "MainVs",
		ShaderProgramType.Pixel => "MainPs",
		ShaderProgramType.Geometry => "MainGs",
		ShaderProgramType.Hull => "MainHs",
		ShaderProgramType.Domain => "MainDs",
		ShaderProgramType.Compute => "MainCs",
		ShaderProgramType.Task => "MainTs",
		ShaderProgramType.Mesh => "MainMs",
		_ => "main",
	};
}
