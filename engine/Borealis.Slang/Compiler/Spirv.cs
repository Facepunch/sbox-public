using Borealis.Vulkan;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Borealis.Slang;

/// <summary>
/// What the compiler needs from SPIR-V itself: the descriptor variables a module really uses (Slang's reflection lists
/// every declared global, used or not) with their names, the vertex inputs it reads, and moving a pixel shader's
/// resources from set 0 to set 1 as vfx does, so the two stages' automatically numbered bindings never collide.
/// </summary>
internal static class Spirv
{
	const int OpName = 5, OpTypeImage = 25, OpTypeSampler = 26, OpTypeSampledImage = 27, OpTypeArray = 28, OpTypeRuntimeArray = 29;
	const int OpTypeStruct = 30, OpTypePointer = 32, OpConstant = 43, OpVariable = 59, OpDecorate = 71;
	const int DecorationSpecId = 1, DecorationBufferBlock = 3, DecorationBuiltIn = 11, DecorationLocation = 30, DecorationBinding = 33, DecorationDescriptorSet = 34;
	const int StorageUniformConstant = 0, StorageInput = 1, StorageUniform = 2, StoragePushConstant = 9, StorageBuffer = 12;

	// The capability section comes first. GroupNonUniform through GroupNonUniformQuad require subgroup support.
	internal static bool UsesSubgroups( ReadOnlySpan<byte> spirv )
	{
		const int opCapability = 17;
		var words = Words( spirv );
		for ( int i = 5; i < words.Length && (words[i] & 0xffff) == opCapability; i += 2 )
		{
			if ( words[i] >> 16 != 2 || i + 1 >= words.Length ) throw new InvalidDataException( "Malformed SPIR-V capability" );
			if ( words[i + 1] is >= 61 and <= 68 ) return true;
		}
		return false;
	}

	/// <summary>A descriptor variable: name, set, binding, what it is, array count (0 unbounded), image shape.</summary>
	public readonly record struct Variable( string Name, int Set, int Binding, BindingKind Kind, int Count, TextureShape Shape );

	/// <summary>Assign stage-local sampler slots in place and reflect the resulting module.</summary>
	public static (List<Variable> Variables, List<int> Inputs, bool PushConstants) AssignBindings( Span<byte> spirv, string path, string entry )
	{
		var words = Words( spirv );
		var names = new Dictionary<uint, string>();
		var types = new Dictionary<uint, (int Op, int Start)>();
		var constants = new Dictionary<uint, uint>();
		var decorations = new Dictionary<uint, Dictionary<int, uint>>();
		var bindingWords = new Dictionary<uint, int>();
		var variables = new List<(uint Id, uint Type, int Storage)>();

		for ( int i = 5; i < words.Length; )
		{
			var op = (int)(words[i] & 0xFFFF);
			var count = (int)(words[i] >> 16);
			if ( count == 0 || i + count > words.Length ) throw new InvalidDataException( "Malformed SPIR-V" );
			switch ( op )
			{
				case OpName:
					names[words[i + 1]] = ReadString( words, i + 2, i + count );
					break;
				case OpDecorate when words[i + 2] == DecorationBinding:
					bindingWords[words[i + 1]] = i + 3;
					break;
				case OpDecorate:
					if ( !decorations.TryGetValue( words[i + 1], out var set ) ) decorations[words[i + 1]] = set = new();
					set[(int)words[i + 2]] = count > 3 ? words[i + 3] : 1;
					break;
				case OpTypeImage or OpTypeSampler or OpTypeSampledImage or OpTypeArray or OpTypeRuntimeArray or OpTypeStruct or OpTypePointer:
					types[words[i + 1]] = (op, i + 2);
					break;
				case OpConstant:
					constants[words[i + 2]] = words[i + 3];
					break;
				case OpVariable:
					variables.Add( (words[i + 2], words[i + 1], (int)words[i + 3]) );
					break;
			}

			i += count;
		}

		var result = new List<Variable>();
		List<(Variable Sampler, int Word)> overflow = null;
		var inputs = new List<int>();
		var push = false;
		foreach ( var (id, pointerType, storage) in variables )
		{
			decorations.TryGetValue( id, out var decorated );
			if ( storage == StorageInput )
			{
				if ( decorated is not null && decorated.TryGetValue( DecorationLocation, out var location ) && !decorated.ContainsKey( DecorationBuiltIn ) ) inputs.Add( (int)location );
				continue;
			}

			if ( storage == StoragePushConstant )
			{
				push = true;
				continue;
			}

			if ( decorated is null || !decorated.TryGetValue( DecorationDescriptorSet, out var descriptorSet ) || !bindingWords.TryGetValue( id, out var bindingWord ) ) continue;
			var binding = words[bindingWord];
			if ( storage != StorageUniformConstant && storage != StorageUniform && storage != StorageBuffer ) continue;

			var element = words[types[pointerType].Start + 1];
			var arrayCount = 1;
			if ( types.TryGetValue( element, out var t ) && t.Op is OpTypeArray or OpTypeRuntimeArray )
			{
				arrayCount = t.Op == OpTypeArray ? (int)constants.GetValueOrDefault( words[t.Start + 1] ) : 0;
				element = words[t.Start];
			}

			var (elementOp, elementStart) = types.TryGetValue( element, out var e ) ? e : (0, 0);
			var kind = BindingKind.Texture;
			var shape = TextureShape.None;
			switch ( elementOp )
			{
				case OpTypeStruct:
					decorations.TryGetValue( element, out var structDecorations );
					kind = storage == StorageBuffer || (structDecorations?.ContainsKey( DecorationBufferBlock ) ?? false) ? BindingKind.Buffer : BindingKind.ConstantBuffer;
					break;
				case OpTypeImage:
					var dim = words[elementStart + 1];
					var arrayed = words[elementStart + 3] != 0;
					shape = dim switch
					{
						2 => TextureShape.Texture3D,
						3 => arrayed ? TextureShape.CubeArray : TextureShape.Cube,
						_ => arrayed ? TextureShape.Texture2DArray : TextureShape.Texture2D,
					};
					kind = words[elementStart + 5] == 2 ? BindingKind.StorageTexture : BindingKind.Texture;
					break;
				case OpTypeSampler:
					kind = BindingKind.Sampler;
					break;
				default:
					throw new InvalidDataException( $"SPIR-V binding {descriptorSet}.{binding} of a type the compiler doesn't describe (op {elementOp})" );
			}

			var variable = new Variable( names.GetValueOrDefault( id ) ?? "", (int)descriptorSet, (int)binding, kind, arrayCount, shape );
			// Slang numbers even unused declarations. Wait until we know every live slot before filling the holes.
			if ( kind == BindingKind.Sampler && descriptorSet is ShaderAbi.VertexSet or ShaderAbi.FragmentSet && binding >= ShaderAbi.TextureBase )
			{
				(overflow ??= []).Add( (variable, bindingWord) );
				continue;
			}

			// Views of the same buffer and the bindless texture arrays intentionally alias.
			var alias = result.FindIndex( v => v.Set == variable.Set && v.Binding == variable.Binding );
			if ( alias < 0 ) result.Add( variable );
			else if ( result[alias].Kind != kind )
				throw new ShaderCompileException( path, $"{entry}: set {descriptorSet} binding {binding} is shared by {result[alias].Name} ({result[alias].Kind}) and {variable.Name} ({kind})" );
		}

		if ( overflow is not null )
		{
			foreach ( var group in overflow.GroupBy( x => (x.Sampler.Set, x.Sampler.Binding) ) )
			{
				var sampler = group.First().Sampler;
				var slot = ShaderAbi.SamplerBase;
				while ( slot < ShaderAbi.TextureBase && result.Exists( v => v.Set == sampler.Set && v.Binding == slot ) ) slot++;
				if ( slot == ShaderAbi.TextureBase )
					throw new ShaderCompileException( path, $"{entry}: no free sampler binding for {sampler.Name} in set {sampler.Set} (limit {ShaderAbi.TextureBase - ShaderAbi.SamplerBase})" );

				// Rewrite only the sampler IDs. A texture or buffer can already occupy the original binding.
				foreach ( var (_, word) in group )
					BinaryPrimitives.WriteUInt32LittleEndian( spirv[(word * 4)..], (uint)slot );
				result.Add( sampler with { Binding = slot } );
			}
		}

		result.Sort( ( a, b ) => a.Set != b.Set ? a.Set.CompareTo( b.Set ) : a.Binding.CompareTo( b.Binding ) );
		inputs.Sort();
		return (result, inputs, push);
	}

	/// <summary>The built-ins the module declares (<c>BuiltIn</c> decorations: 42 <c>VertexIndex</c>, 43 <c>InstanceIndex</c>, ...).</summary>
	public static List<int> BuiltIns( ReadOnlySpan<byte> spirv )
	{
		const int DecorationBuiltIn = 11;
		var words = Words( spirv );
		var builtIns = new List<int>();
		for ( int i = 5; i < words.Length; )
		{
			var op = (int)(words[i] & 0xFFFF);
			var count = (int)(words[i] >> 16);
			if ( count == 0 ) break;
			if ( op == OpDecorate && count >= 4 && words[i + 2] == DecorationBuiltIn ) builtIns.Add( (int)words[i + 3] );
			i += count;
		}

		return builtIns;
	}

	/// <summary>The specialization constant ids the module declares (<c>SpecId</c> decorations).</summary>
	public static List<int> SpecializationIds( ReadOnlySpan<byte> spirv )
	{
		var words = Words( spirv );
		var ids = new List<int>();
		for ( int i = 5; i < words.Length; )
		{
			var op = (int)(words[i] & 0xFFFF);
			var count = (int)(words[i] >> 16);
			if ( count == 0 ) break;
			if ( op == OpDecorate && count >= 4 && words[i + 2] == DecorationSpecId ) ids.Add( (int)words[i + 3] );
			i += count;
		}

		return ids;
	}

	/// <summary>
	/// What the code reads of the struct block <paramref name="variable"/> names: each member an access chain on it starts
	/// at, as its name (<c>OpMemberName</c>) or, where the module has none, its byte offset. Empty when the variable isn't
	/// there; null when the block is read whole or through a member index that isn't constant.
	/// </summary>
	public static List<(string Name, int Offset)> ReadMembers( ReadOnlySpan<byte> spirv, string variable )
	{
		const int OpMemberName = 6, OpLoad = 61, OpAccessChain = 65, OpInBoundsAccessChain = 66, OpCopyMemory = 63, OpMemberDecorate = 72, DecorationOffset = 35;
		var words = Words( spirv );
		uint id = 0;
		var pointers = new Dictionary<uint, uint>();
		var variableTypes = new Dictionary<uint, uint>();
		var constants = new Dictionary<uint, uint>();
		var memberNames = new Dictionary<(uint, uint), string>();
		var memberOffsets = new Dictionary<(uint, uint), int>();
		var read = new SortedSet<uint>();
		var whole = false;

		for ( int i = 5; i < words.Length; )
		{
			var op = (int)(words[i] & 0xFFFF);
			var count = (int)(words[i] >> 16);
			if ( count == 0 || i + count > words.Length ) throw new InvalidDataException( "Malformed SPIR-V" );
			switch ( op )
			{
				case OpName when id == 0 && ReadString( words, i + 2, i + count ) == variable:
					id = words[i + 1];
					break;
				case OpMemberName:
					memberNames[(words[i + 1], words[i + 2])] = ReadString( words, i + 3, i + count );
					break;
				case OpMemberDecorate when count >= 5 && words[i + 3] == DecorationOffset:
					memberOffsets[(words[i + 1], words[i + 2])] = (int)words[i + 4];
					break;
				case OpTypePointer:
					pointers[words[i + 1]] = words[i + 3];
					break;
				case OpConstant:
					constants[words[i + 2]] = words[i + 3];
					break;
				case OpVariable:
					variableTypes[words[i + 2]] = words[i + 1];
					break;
				case OpAccessChain or OpInBoundsAccessChain when id != 0 && words[i + 3] == id:
					if ( count > 4 && constants.TryGetValue( words[i + 4], out var member ) ) read.Add( member );
					else whole = true;
					break;
				case OpLoad when id != 0 && words[i + 3] == id:
				case OpCopyMemory when id != 0 && (words[i + 1] == id || words[i + 2] == id):
					whole = true;
					break;
			}

			i += count;
		}

		if ( id == 0 || !variableTypes.TryGetValue( id, out var pointer ) ) return [];
		if ( whole ) return null;
		var block = pointers.GetValueOrDefault( pointer );
		return [.. read.Select( m => (memberNames.GetValueOrDefault( (block, m) ), memberOffsets.TryGetValue( (block, m), out var offset ) ? offset : -1) )];
	}

	/// <summary>Move every descriptor in set <paramref name="from"/> to set <paramref name="to"/>.</summary>
	public static byte[] MoveSet( byte[] spirv, int from, int to )
	{
		var copy = (byte[])spirv.Clone();
		var words = Words( copy );
		for ( int i = 5; i < words.Length; )
		{
			var op = (int)(words[i] & 0xFFFF);
			var count = (int)(words[i] >> 16);
			if ( op == OpDecorate && count >= 4 && words[i + 2] == DecorationDescriptorSet && words[i + 3] == from )
				BinaryPrimitives.WriteUInt32LittleEndian( copy.AsSpan( (i + 3) * 4 ), (uint)to );
			i += count;
		}

		return copy;
	}

	/// <summary>The variables bound at (<paramref name="set"/>, <paramref name="binding"/>) bound at (<paramref name="toSet"/>, <paramref name="toBinding"/>) instead.</summary>
	public static byte[] MoveBinding( byte[] spirv, int set, int binding, int toSet, int toBinding )
	{
		var copy = (byte[])spirv.Clone();
		var words = Words( copy );
		var sets = new Dictionary<uint, int>();
		var bindings = new Dictionary<uint, int>();
		for ( int i = 5; i < words.Length; )
		{
			var op = (int)(words[i] & 0xFFFF);
			var count = (int)(words[i] >> 16);
			if ( count == 0 ) break;
			if ( op == OpDecorate && count >= 4 && words[i + 2] == DecorationDescriptorSet ) sets[words[i + 1]] = i + 3;
			if ( op == OpDecorate && count >= 4 && words[i + 2] == DecorationBinding ) bindings[words[i + 1]] = i + 3;
			i += count;
		}

		foreach ( var (id, at) in sets )
		{
			if ( words[at] != set || !bindings.TryGetValue( id, out var bindingAt ) || words[bindingAt] != binding ) continue;
			BinaryPrimitives.WriteUInt32LittleEndian( copy.AsSpan( at * 4 ), (uint)toSet );
			BinaryPrimitives.WriteUInt32LittleEndian( copy.AsSpan( bindingAt * 4 ), (uint)toBinding );
		}

		return copy;
	}

	/// <summary>
	/// Whether two modules hold the same instructions, ids and declaration order aside: the multiset of each instruction's
	/// opcode and word count, debug names, source lines and decorations left out (a type Slang declared with an
	/// <c>ArrayStride</c> for a use the optimizer then removed can still be the one a live access chain takes). What tells
	/// whether a hook changed a stage's code.
	/// </summary>
	public static bool SameShape( ReadOnlySpan<byte> a, ReadOnlySpan<byte> b )
	{
		static Dictionary<uint, int> Shape( uint[] words )
		{
			var shape = new Dictionary<uint, int>();
			for ( int at = 5; at < words.Length; )
			{
				var count = (int)(words[at] >> 16);
				var opcode = words[at] & 0xffff;
				if ( count == 0 ) break;
				// OpSourceContinued, OpSource, OpSourceExtension, OpName, OpMemberName, OpString, OpLine, OpNoLine, OpModuleProcessed;
				// OpDecorate, OpMemberDecorate, OpDecorateId, OpDecorateString, OpMemberDecorateString
				if ( opcode is not (2 or 3 or 4 or 5 or 6 or 7 or 8 or 317 or 330 or 71 or 72 or 332 or 5632 or 5633) ) shape[words[at]] = shape.GetValueOrDefault( words[at] ) + 1;
				at += count;
			}

			return shape;
		}

		var x = Shape( Words( a ) );
		var y = Shape( Words( b ) );
		return x.Count == y.Count && x.All( kv => y.TryGetValue( kv.Key, out var n ) && n == kv.Value );
	}

	static uint[] Words( ReadOnlySpan<byte> spirv )
	{
		if ( spirv.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian( spirv ) != 0x07230203 ) throw new InvalidDataException( "Not SPIR-V" );
		var words = new uint[spirv.Length / 4];
		for ( int i = 0; i < words.Length; i++ ) words[i] = BinaryPrimitives.ReadUInt32LittleEndian( spirv[(i * 4)..] );
		return words;
	}

	static string ReadString( uint[] words, int start, int end )
	{
		var bytes = new List<byte>();
		for ( int i = start; i < end; i++ )
		{
			for ( int b = 0; b < 4; b++ )
			{
				var c = (byte)(words[i] >> (8 * b));
				if ( c == 0 ) return Encoding.UTF8.GetString( bytes.ToArray() );
				bytes.Add( c );
			}
		}

		return Encoding.UTF8.GetString( bytes.ToArray() );
	}
}
