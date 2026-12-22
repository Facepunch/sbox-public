using Borealis.Shaders;
using Borealis.Vulkan;
using Borealis.Source2.Compression;
using Borealis.Source2.Resources;
using System.IO;

namespace Borealis.Source2.Shaders;

internal sealed class ShaderProgramReader
{
	readonly ShaderProgram program;
	readonly byte[] data;
	readonly int start;
	readonly uint[] comboOffsets;
	readonly SharedModuleGroup[] sharedGroups;
	readonly (int Group, int Offset, int Size)[] sharedModules;
	readonly Dictionary<int, ShaderBytecode> resolvedShared = new();

	internal static ShaderProgram Read( ShaderFile shader, ShaderProgramType type, ByteReader reader, int start, int vcs, int programCount )
		=> new ShaderProgramReader( shader, type, reader, start, vcs, programCount ).program;

	ShaderProgramReader( ShaderFile shader, ShaderProgramType type, ByteReader reader, int start, int vcs, int programCount )
	{
		program = new ShaderProgram( shader, type, Array.Empty<ShaderVariable>(), Array.Empty<ConstantBufferLayout>() );
		program.DecodeCombo = ReadCombo;
		program.VcsVersion = vcs;
		data = reader.Data;
		this.start = start;

		reader.Skip( 16 * (type == ShaderProgramType.Features ? programCount : 1) );
		reader.Skip( 16 );
		reader.Int();

		program.StaticCombos = ReadCombos( reader, vcs );
		program.StaticRules = ReadRules( reader );
		program.DynamicCombos = ReadCombos( reader, vcs );
		SkipRules( reader );

		program.Variables = new ShaderVariable[reader.Count( 1000 )];
		for ( int i = 0; i < program.Variables.Length; i++ ) program.Variables[i] = ReadVariable( reader, vcs );

		var processors = reader.Count( 1000 );
		reader.Skip( processors * (4 + 16 + 4 + 256) );

		program.ConstantBuffers = new ConstantBufferLayout[reader.Count( 128 )];
		for ( int i = 0; i < program.ConstantBuffers.Length; i++ )
		{
			var name = reader.Fixed( 64 );
			var size = (int)(reader.UInt() & 0x7FFF);
			reader.Int();
			var members = new (string, int, int, int, int)[reader.Count( 4096 )];
			// Offsets are stored in 4-byte units
			for ( int j = 0; j < members.Length; j++ ) members[j] = (reader.Fixed( 64 ), reader.Int() * 4, reader.Int(), reader.Int(), reader.Int());
			reader.UInt();
			program.ConstantBuffers[i] = new ConstantBufferLayout { Name = name, Size = size, Members = members };
		}

		program.InputSignatures = [];
		if ( type is ShaderProgramType.Vertex or ShaderProgramType.Features )
		{
			program.InputSignatures = new InputElement[reader.Count( 500 )][];
			for ( int i = 0; i < program.InputSignatures.Length; i++ )
			{
				var elements = new InputElement[reader.Count( 64 )];
				for ( int j = 0; j < elements.Length; j++ ) elements[j] = new InputElement( reader.Terminated(), reader.Terminated(), reader.Terminated(), reader.Int() );
				program.InputSignatures[i] = elements;
			}
		}

		var count = reader.Count( 10_000_000 );
		var groups = new List<SharedModuleGroup>();
		var modules = new List<(int, int, int)>();
		if ( type != ShaderProgramType.Features && vcs >= 67 )
		{
			var moduleCount = reader.UInt();
			if ( moduleCount > 1_000_000 ) throw new InvalidDataException( $"{shader.Name}: {moduleCount} shared modules" );
			while ( modules.Count < moduleCount )
			{
				var groupCount = (int)reader.UInt();
				var rawSize = (int)reader.UInt();
				var packedSize = (int)reader.UInt();
				if ( groupCount is <= 0 or > 16 ) throw new InvalidDataException( $"{shader.Name}: shared module group of {groupCount}" );

				var offset = 0;
				for ( int j = 0; j < groupCount; j++ )
				{
					var size = (int)reader.UInt();
					modules.Add( (groups.Count, offset, size) );
					offset += size;
				}

				if ( offset != rawSize ) throw new InvalidDataException( $"{shader.Name}: shared module sizes don't add up" );
				groups.Add( new SharedModuleGroup( reader.Position, packedSize, rawSize ) );
				reader.Skip( packedSize );
			}
		}

		sharedGroups = [.. groups];
		sharedModules = [.. modules];

		program.CompiledComboIds = new ulong[count];
		for ( int i = 0; i < count; i++ ) program.CompiledComboIds[i] = reader.ULong();
		comboOffsets = new uint[count == 0 ? 0 : count + 1];
		for ( int i = 0; i < comboOffsets.Length; i++ ) comboOffsets[i] = reader.UInt();

		var dynamicCount = 1L;
		foreach ( var combo in program.DynamicCombos ) dynamicCount *= combo.Count;
		program.DynamicComboCount = (int)dynamicCount;
	}

	static ShaderCombo[] ReadCombos( ByteReader reader, int vcs )
	{
		var combos = new ShaderCombo[reader.Count( 1000 )];
		ulong stride = 1;
		for ( int i = 0; i < combos.Length; i++ )
		{
			var name = reader.Fixed( 64 );
			var group = reader.Fixed( 64 );
			reader.Int();
			var specialization = vcs >= 67 && reader.Int() != 0;
			var min = (int)reader.UInt();
			var max = (int)reader.UInt();
			var source = reader.Int();
			var feature = (short)reader.Int();
			if ( vcs >= 66 )
			{
				reader.Int();
				reader.Int();
			}

			var strings = new string[reader.Count( 1000 )];
			for ( int j = 0; j < strings.Length; j++ ) strings[j] = reader.Terminated();

			combos[i] = new ShaderCombo
			{
				Name = name,
				Group = group,
				Specialization = specialization,
				Min = min,
				Max = max,
				Source = source,
				FeatureIndex = feature,
				Strings = strings,
				Stride = stride,
			};

			// FixupComboArray: each combo's stride is the product of the ranges before it
			stride *= (ulong)combos[i].Count;
		}

		return combos;
	}

	static void SkipRules( ByteReader reader )
	{
		var count = reader.Count( 1000 );
		reader.Skip( count * (4 + 4 + 16 + 16 * 4 * 3 + 256) );
	}

	// CVfxRule as written: the rule and its type, each argument's type (a byte), index and value, the rule's extra data
	// (AllowN's allowed count and argument count, Requires' required count and argument count), and its error text
	static ShaderRule[] ReadRules( ByteReader reader )
	{
		var rules = new ShaderRule[reader.Count( 1000 )];
		for ( int i = 0; i < rules.Length; i++ )
		{
			var rule = (ShaderRuleKind)reader.Int();
			var type = (ShaderRuleType)reader.Int();
			var argTypes = reader.Bytes( 16 );
			var indices = new int[16];
			var values = new int[16];
			var extra = new int[16];
			for ( int a = 0; a < 16; a++ ) indices[a] = reader.Int();
			for ( int a = 0; a < 16; a++ ) values[a] = reader.Int();
			for ( int a = 0; a < 16; a++ ) extra[a] = reader.Int();
			reader.Skip( 256 );
			rules[i] = new ShaderRule( rule, type, Array.ConvertAll( argTypes, t => (ShaderRuleType)t ), indices, values, extra );
		}

		return rules;
	}

	static ShaderVariable ReadVariable( ByteReader reader, int vcs )
	{
		if ( vcs >= 68 )
		{
			var activeIf = (int)reader.UInt();
			if ( activeIf > 256 ) throw new InvalidDataException( $"ActiveIf of {activeIf} bytes" );
			reader.Skip( activeIf );
		}

		var name = reader.Fixed( 64 );
		var uiGroup = reader.Fixed( 64 );
		var uiType = reader.Int();
		var uiStep = reader.Float();
		var attribute = reader.Fixed( 64 );
		var source = (VariableSource)reader.Int();
		byte[] expression = null;
		if ( source is VariableSource.Expression or VariableSource.MaterialAndExpression ) expression = reader.Bytes( (int)reader.UInt() );

		var sourceIndex = reader.Int();
		var type = (VariableType)reader.Int();
		var register = (RegisterType)reader.Int();
		reader.UInt();
		var elements = reader.Int();
		var renderState = reader.Int();
		var defaultTexture = reader.Fixed( 64 );
		var intDefault = new[] { reader.Int(), reader.Int(), reader.Int(), reader.Int() };
		var intMin = new[] { reader.Int(), reader.Int(), reader.Int(), reader.Int() };
		var intMax = new[] { reader.Int(), reader.Int(), reader.Int(), reader.Int() };
		var floatDefault = new[] { reader.Float(), reader.Float(), reader.Float(), reader.Float() };
		var floatMin = new[] { reader.Float(), reader.Float(), reader.Float(), reader.Float() };
		var floatMax = new[] { reader.Float(), reader.Float(), reader.Float(), reader.Float() };
		// Output format, channel count and channel processors, input colour space and precision
		reader.Skip( 4 + 4 + 16 + 4 + 4 );
		var textureEnding = reader.Fixed( 32 );
		reader.Skip( 32 );

		return new ShaderVariable
		{
			Name = name,
			Attribute = attribute,
			Source = source,
			SourceIndex = sourceIndex,
			Type = type,
			Register = register,
			RegisterElements = elements,
			RenderStateId = renderState,
			DefaultTexture = defaultTexture,
			IntDefault = intDefault,
			FloatDefault = floatDefault,
			Expression = expression,
			UiGroup = uiGroup,
			UiType = uiType,
			UiStep = uiStep,
			IntMin = intMin,
			IntMax = intMax,
			FloatMin = floatMin,
			FloatMax = floatMax,
			TextureEnding = textureEnding,
		};
	}

	StaticCombo ReadCombo( ulong id, bool shaders )
	{
		var index = Array.BinarySearch( program.CompiledComboIds, id );
		if ( index < 0 ) throw new KeyNotFoundException( $"{program.Shader.Name}: {program.Type} has no static combo {id}" );

		var blob = Decompress( data, start + (int)comboOffsets[index], program.Type == ShaderProgramType.Features );
		return StaticComboReader.Read( program, id, blob, SharedModule, shaders );
	}

	/// <summary>
	/// <c>CVfxStaticComboData::Decompress</c>: <c>-compression, size, compressed size</c>, then the data.
	/// </summary>
	static byte[] Decompress( byte[] data, int offset, bool features )
	{
		var reader = new ByteReader( data, offset );
		var token = reader.Int();
		int compression, size, packed;
		if ( token < 0 )
		{
			compression = -token;
			size = reader.Int();
			packed = reader.Int();
		}
		else
		{
			if ( !features ) throw new InvalidDataException( "LZMA-compressed static combo (VCS too old)" );
			compression = 1;
			packed = size = token;
		}

		var source = reader.Span( packed );
		return compression switch
		{
			1 => source.ToArray(),
			2 => Zstd.Decompress( source, size ),
			3 => Zstd.Decompress( source, size, Zstd.VfxDictionary ),
			4 => Lz4.Decompress( source, size ),
			_ => throw new InvalidDataException( $"Static combo compression {compression}" ),
		};
	}

	/// <summary>
	/// A shared module (VCS 67+) with <paramref name="constants"/> applied: the shader a reference stands for.
	/// </summary>
	internal ShaderBytecode SharedModule( int index, SpecializationConstant[] constants )
	{
		if ( (uint)index >= (uint)sharedModules.Length ) throw new InvalidDataException( $"{program.Shader.Name}: shared module {index} of {sharedModules.Length}" );

		ShaderBytecode module;
		lock ( resolvedShared )
		{
			if ( !resolvedShared.TryGetValue( index, out module ) )
			{
				var (group, offset, size) = sharedModules[index];
				var bytes = sharedGroups[group].Decompress( data ).AsSpan( offset, size ).ToArray();
				module = ShaderBytecodeReader.Read( bytes, SharedModule );
				resolvedShared[index] = module;
			}
		}

		return constants.Length == 0 ? module : module.WithConstants( constants );
	}

	/// <summary>
	/// Up to 16 shared modules compressed together; decompressed once.
	/// </summary>
	sealed class SharedModuleGroup( int offset, int packedSize, int rawSize )
	{
		byte[] raw;

		public byte[] Decompress( byte[] data )
		{
			lock ( this )
			{
				return raw ??= Zstd.Decompress( data.AsSpan( offset, packedSize ), rawSize, Zstd.VfxDictionary );
			}
		}
	}

}
