using Borealis.Shaders;
using Borealis.Vulkan;
using Borealis.Source2.Resources;
using System.Buffers.Binary;
using System.IO;

namespace Borealis.Source2.Shaders;

internal static class ShaderBytecodeReader
{
	internal static ShaderBytecode Read( byte[] bytes, Func<int, SpecializationConstant[], ShaderBytecode> sharedModule )
	{
		var version = BinaryPrimitives.ReadInt32LittleEndian( bytes );
		var reader = new ByteReader( bytes, 4 );

		if ( version == 6 )
		{
			var index = (int)reader.UInt();
			var count = (int)reader.UInt();
			if ( count > 64 || bytes.Length != 12 + count * 8 ) throw new InvalidDataException( "Malformed shared shader reference" );
			var constants = new SpecializationConstant[count];
			for ( int i = 0; i < count; i++ ) constants[i] = new SpecializationConstant( reader.UInt(), reader.UInt() );
			return sharedModule( index, constants );
		}

		if ( version is not (4 or 5) ) throw new InvalidDataException( $"Shader file version {version}" );

		var spirv = reader.Bytes( reader.Int() );
		var mapSize = reader.Int();
		var map = mapSize > 0 ? reader.Bytes( mapSize ) : [];

		// Reflection masks: SPIR-V reflection gives the same and more, so they're skipped
		reader.Skip( 2 + 2 + 2 + 8 + 2 + 16 + 16 + 2 + 2 + 16 );
		reader.Skip( reader.Short() * 4 );

		// Hidden UAV counters (HiddenUAVCounter_t): the u register of the buffer each counts, and the counter's own
		var counters = new (int Buffer, int Counter)[reader.Short()];
		for ( int i = 0; i < counters.Length; i++ ) counters[i] = (reader.Byte(), reader.Byte());
		var threads = (reader.Int(), reader.Int(), reader.Int());
		reader.Skip( reader.Short() * 96 );
		var bits = reader.UShort();
		reader.UShort();
		reader.Skip( reader.Short() * 4 );
		reader.Skip( (int)reader.UInt() * 4 );
		var subgroup = reader.Short();

		SpecializationConstant[] own = [];
		if ( version == 5 )
		{
			own = new SpecializationConstant[(int)reader.UInt()];
			for ( int i = 0; i < own.Length; i++ ) own[i] = new SpecializationConstant( reader.UInt(), reader.UInt() );
		}

		var module = new ShaderBytecode
		{
			Spirv = spirv,
			AttributeMap = map,
			StageEntryNames = (bits & (1 << 12)) != 0,
			Constants = own,
			ThreadGroupSize = threads,
			RequiredSubgroupSize = subgroup,
			HiddenCounters = counters,
		};

		module.Shared = module;
		return module;
	}

}
