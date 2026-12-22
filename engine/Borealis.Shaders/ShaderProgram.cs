using Borealis.Vulkan;

namespace Borealis.Shaders;

/// <summary>
/// One program of a shader (<c>CVfxProgramData</c>): its combos and rules, the variables it reads, the constant buffer
/// layouts and vertex input signatures it was compiled against, and its static combos, decompressed on demand.
/// </summary>
public sealed class ShaderProgram
{
	internal ulong[] CompiledComboIds = [];
	internal Func<ulong, bool, StaticCombo> DecodeCombo;
	readonly Dictionary<ulong, StaticCombo> combos = new();

	/// <summary>The shader it's part of.</summary>
	public ShaderFile Shader { get; }

	/// <summary>Which program it is.</summary>
	public ShaderProgramType Type { get; }

	/// <summary>The VCS version it was written with.</summary>
	public int VcsVersion { get; internal set; }

	/// <summary>Static combos, in id order (the first varies fastest).</summary>
	public ShaderCombo[] StaticCombos { get; internal set; }

	/// <summary>Dynamic combos, in id order.</summary>
	public ShaderCombo[] DynamicCombos { get; internal set; }

	/// <summary>
	/// The rules over its static combos: the features program's are the shader's feature rules (<c>FeatureRule</c>), which
	/// a material's feature values go through (<see cref="ShaderRule.Apply"/>).
	/// </summary>
	public ShaderRule[] StaticRules { get; internal set; } = [];

	/// <summary>Every variable the program can read; <see cref="VariableBinding.Variable"/> indexes it.</summary>
	public ShaderVariable[] Variables { get; internal set; }

	/// <summary>Constant buffers the engine fills, by name.</summary>
	public ConstantBufferLayout[] ConstantBuffers { get; internal set; }

	/// <summary>Vertex input signatures (vertex shaders); a static combo names one per dynamic combo.</summary>
	public InputElement[][] InputSignatures { get; internal set; }

	/// <summary>How many static combos survived the rules and were compiled.</summary>
	public int ComboCount => CompiledComboIds.Length;

	/// <summary>The ids of the compiled static combos, ascending.</summary>
	public ReadOnlySpan<ulong> ComboIds => CompiledComboIds;

	/// <summary>How many dynamic combos each static combo has before rules (the product of their ranges).</summary>
	public int DynamicComboCount { get; internal set; }


	/// <summary>
	/// A program for a stage compiled from a module (<see cref="IShaderModules"/>): its variables and constant buffers, no
	/// combos and no compiled static combos.
	/// </summary>
	internal ShaderProgram( ShaderFile shader, ShaderProgramType type, ShaderVariable[] variables, ConstantBufferLayout[] constantBuffers )
	{
		Shader = shader;
		Type = type;
		CompiledComboIds = [];
		StaticCombos = [];
		DynamicCombos = [];
		Variables = variables;
		ConstantBuffers = constantBuffers;
		InputSignatures = [];
		DynamicComboCount = 1;
	}

	/// <summary>
	/// A program a shader with only a module declares (<see cref="ShaderFile.FromModule"/>): its combos, no variables and no
	/// compiled static combos. Strides are set here, in order.
	/// </summary>
	internal ShaderProgram( ShaderFile shader, ShaderProgramType type, ShaderCombo[] staticCombos, ShaderCombo[] dynamicCombos )
		: this( shader, type, Array.Empty<ShaderVariable>(), Array.Empty<ConstantBufferLayout>() )
	{
		StaticCombos = WithStrides( staticCombos );
		DynamicCombos = WithStrides( dynamicCombos );
		var count = 1L;
		foreach ( var combo in DynamicCombos ) count *= combo.Count;
		DynamicComboCount = (int)count;
	}

	static ShaderCombo[] WithStrides( ShaderCombo[] combos )
	{
		ulong stride = 1;
		foreach ( var combo in combos )
		{
			combo.Stride = stride;
			stride *= (ulong)combo.Count;
		}

		return combos;
	}


	/// <summary>Whether static combo <paramref name="id"/> was compiled (rules skip some).</summary>
	public bool HasCombo( ulong id ) => Array.BinarySearch( CompiledComboIds, id ) >= 0;

	/// <summary>
	/// Decompress and read static combo <paramref name="id"/>; cached. Throws if rules skipped it.
	/// </summary>
	public StaticCombo LoadCombo( ulong id )
	{
		lock ( combos )
		{
			if ( combos.TryGetValue( id, out var cached ) ) return cached;
		}

		var combo = ReadCombo( id, shaders: true );
		lock ( combos )
		{
			if ( combos.TryGetValue( id, out var cached ) ) return cached;
			combos.Add( id, combo );
		}
		return combo;
	}

	/// <summary>
	/// Static combo <paramref name="id"/>'s variables and render states without its shaders (each <see cref="DynamicCombo.Shader"/>
	/// null): the shared modules they reference aren't decompressed. The loaded combo when there is one; not cached otherwise.
	/// Throws if rules skipped it.
	/// </summary>
	public StaticCombo LoadComboStates( ulong id )
	{
		lock ( combos )
		{
			if ( combos.TryGetValue( id, out var cached ) ) return cached;
		}

		return ReadCombo( id, shaders: false );
	}

	StaticCombo ReadCombo( ulong id, bool shaders ) => DecodeCombo?.Invoke( id, shaders )
		?? throw new KeyNotFoundException( $"{Shader.Name}: {Type} has no static combo {id}" );

	/// <inheritdoc/>
	public override string ToString() => $"{Shader.Name} {Type}";
}
