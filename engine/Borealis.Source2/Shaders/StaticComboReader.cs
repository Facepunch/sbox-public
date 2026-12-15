using Borealis.Shaders;
using Borealis.Vulkan;
using Borealis.Source2.Resources;
using System.IO;

namespace Borealis.Source2.Shaders;

internal static class StaticComboReader
{
	internal static StaticCombo Read( ShaderProgram program, ulong id, byte[] blob, Func<int, SpecializationConstant[], ShaderBytecode> sharedModule, bool shaders = true )
	{
		var combo = new StaticCombo( program, 0 );
		combo.Id = id;
		var type = program.Type;
		var reader = new ByteReader( blob );

		combo.Used = ReadBindings( reader, type != ShaderProgramType.Features );

		var attributes = new ShaderAttribute[reader.Short()];
		for ( int i = 0; i < attributes.Length; i++ )
		{
			var name = reader.Terminated();
			reader.UInt();
			var attributeType = (VariableType)reader.Byte();
			var binding = reader.Short();
			object value = null;
			if ( binding == -1 )
			{
				var expression = (int)reader.UInt();
				if ( expression > 0 )
				{
					value = reader.Bytes( expression );
				}
				else
				{
					value = attributeType switch
					{
						VariableType.Bool => reader.Byte() != 0,
						VariableType.Int => reader.Int(),
						VariableType.Float => reader.Float(),
						VariableType.Float2 => new[] { reader.Float(), reader.Float() },
						VariableType.Float3 => new[] { reader.Float(), reader.Float(), reader.Float() },
						VariableType.Float4 => new[] { reader.Float(), reader.Float(), reader.Float(), reader.Float() },
						_ => null,
					};
				}
			}

			attributes[i] = new ShaderAttribute( name, attributeType, binding, value );
		}

		combo.Attributes = attributes;

		short[] signatures = [];
		if ( type is ShaderProgramType.Vertex or ShaderProgramType.Features )
		{
			signatures = new short[reader.CompactCount()];
			for ( int i = 0; i < signatures.Length; i++ ) signatures[i] = reader.Short();
		}

		if ( type == ShaderProgramType.Features )
		{
			combo.Shaders = [];
			combo.DynamicCombos = [];
			combo.DynamicById = [];
			return combo;
		}

		var variables = new VariableBinding[reader.CompactCount()][];
		for ( int i = 0; i < variables.Length; i++ ) variables[i] = ReadBindings( reader, true );

		var buffers = new (int Slot, int Set)[reader.CompactCount()];
		for ( int i = 0; i < buffers.Length; i++ ) buffers[i] = (reader.Byte(), reader.Byte());

		combo.ConstantBufferSize = (int)reader.UInt();
		reader.Byte();

		var shaderStart = reader.Position;
		var bytecode = new ShaderBytecode[reader.Int()];
		var shaderOffsets = new int[bytecode.Length];
		reader.Byte();
		for ( int i = 0; i < bytecode.Length; i++ )
		{
			shaderOffsets[i] = reader.Position - shaderStart;
			var size = reader.Int();
			var bytes = reader.Span( size );
			reader.Skip( 16 );
			bytecode[i] = size == 0 || !shaders ? null : ShaderBytecodeReader.Read( bytes.ToArray(), sharedModule );
		}

		combo.Shaders = bytecode;

		var dynamic = new DynamicCombo[reader.Int()];
		combo.DynamicById = new DynamicCombo[program.DynamicComboCount];
		for ( int i = 0; i < dynamic.Length; i++ )
		{
			var dynamicId = reader.Long();
			var shader = reader.Int();
			reader.Int();

			ShaderRenderState renderState = null;
			if ( type is ShaderProgramType.Pixel or ShaderProgramType.PixelRenderState ) renderState = ShaderRenderStateReader.Read( reader );
			if ( type == ShaderProgramType.Hull ) reader.Byte();

			var index = (int)dynamicId;
			dynamic[i] = new DynamicCombo
			{
				Id = (ulong)dynamicId,
				Shader = bytecode[shader],
				Variables = index < variables.Length ? variables[index] : [],
				ConstantBuffer = index < buffers.Length && buffers[index].Slot != 255 ? buffers[index] : (-1, -1),
				InputSignature = index < signatures.Length && signatures[index] >= 0 ? program.InputSignatures[signatures[index]] : null,
				RenderState = renderState,
			};

			if ( index < combo.DynamicById.Length ) combo.DynamicById[index] = dynamic[i];
		}

		combo.DynamicCombos = dynamic;
		if ( reader.Remaining != 0 ) throw new InvalidDataException( $"{program}: static combo {id} has {reader.Remaining} bytes left over" );
		return combo;
	}

	static VariableBinding[] ReadBindings( ByteReader reader, bool offsets )
	{
		var count = reader.Int();
		reader.Int();
		reader.Int();
		var bindings = new VariableBinding[count];
		for ( int i = 0; i < count; i++ )
		{
			var packed = reader.UShort();
			var offset = offsets ? reader.UShort() : 0;
			bindings[i] = new VariableBinding( packed & 0xFFF, packed >> 12, offset );
		}

		return bindings;
	}

}
