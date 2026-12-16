using Borealis.Vulkan;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Borealis.Shaders;

/// <summary>
/// What a SPIR-V module binds and reads, from its decorations and types: descriptor bindings, vertex inputs, entry
/// points and specialization constant ids. vfx strips debug names, so this is about shapes, not names; the VCS tables
/// say what each binding is for.
/// </summary>
public sealed partial class SpirvReflection
{
	/// <summary>Descriptor bindings, by set then binding.</summary>
	public IReadOnlyList<SpirvBinding> Bindings { get; }

	/// <summary>Stage inputs with a location (vertex inputs, for a vertex shader).</summary>
	public IReadOnlyList<SpirvInput> Inputs { get; }

	/// <summary>
	/// Stage outputs with a location (a pixel shader's colour targets), across the module's entry points: a module with
	/// several pixel entries lists each one's.
	/// </summary>
	public IReadOnlyList<SpirvInput> Outputs { get; }

	/// <summary>Entry point names.</summary>
	public IReadOnlyList<string> EntryPoints { get; }

	/// <summary>Specialization constant ids it declares.</summary>
	public IReadOnlyList<uint> SpecializationIds { get; }

	/// <summary>
	/// Uniform buffers' members as compiled: offsets and sizes always, names where the module keeps them (vfx strips them,
	/// Slang keeps them). A compiler may drop members nothing reads.
	/// </summary>
	public IReadOnlyList<SpirvBlock> Blocks { get; }

	/// <summary>
	/// Whether a pixel shader can leave or change the depth it's drawn at: it discards (<c>clip</c>, <c>discard</c>: a kill,
	/// terminate or demote instruction) or writes depth or the sample mask. Its depth draws then need it.
	/// </summary>
	public bool Discards { get; }

	/// <summary>
	/// Whether the stage reads its instance's index (<c>SV_InstanceID</c>, <c>SV_VulkanInstanceID</c>): draws that change which
	/// instance is which (culled instances left out) would change what it does with it.
	/// </summary>
	public bool ReadsInstanceIndex { get; }

	/// <summary>
	/// Whether the stage reads its vertex or instance number within its draw (<c>SV_VertexID</c>, <c>SV_InstanceID</c>: the
	/// index less the draw's base vertex or first instance). A GPU-driven form reads them as its CPU-driven draw has them where a
	/// command draws as that draw did: an unculled call's (a mesh draw's instances one command), not a culled call's, whose
	/// commands are an instance, a fragment or a meshlet each.
	/// </summary>
	public bool ReadsDrawIds { get; }

	SpirvReflection( List<SpirvBinding> bindings, List<SpirvInput> inputs, List<SpirvInput> outputs, List<string> entryPoints, List<uint> specialization, List<SpirvBlock> blocks, bool discards, bool readsInstanceIndex, bool readsDrawIds )
	{
		Discards = discards;
		ReadsInstanceIndex = readsInstanceIndex;
		ReadsDrawIds = readsDrawIds;
		Bindings = bindings;
		Inputs = inputs;
		Outputs = outputs;
		EntryPoints = entryPoints;
		SpecializationIds = specialization;
		Blocks = blocks;
	}

	const int OpEntryPoint = 15, OpTypeVoid = 19, OpTypeBool = 20, OpTypeInt = 21, OpTypeFloat = 22, OpTypeVector = 23, OpTypeMatrix = 24;
	const int OpTypeImage = 25, OpTypeSampler = 26, OpTypeSampledImage = 27, OpTypeArray = 28, OpTypeRuntimeArray = 29, OpTypeStruct = 30;
	const int OpTypePointer = 32, OpConstant = 43, OpVariable = 59, OpDecorate = 71, OpMemberDecorate = 72, OpName = 5, OpMemberName = 6;
	const int DecorationSpecId = 1, DecorationBufferBlock = 3, DecorationArrayStride = 6, DecorationMatrixStride = 7, DecorationBuiltIn = 11, DecorationLocation = 30;
	const int DecorationOffset = 35;
	const int DecorationBinding = 33, DecorationDescriptorSet = 34;
	const int StorageUniformConstant = 0, StorageInput = 1, StorageUniform = 2, StorageBuffer = 12;
	const int OpKill = 252, OpTerminateInvocation = 4416, OpDemoteToHelperInvocation = 5380, BuiltInSampleMask = 20, BuiltInFragDepth = 22, BuiltInInstanceIndex = 43, BuiltInBaseVertex = 4424, BuiltInBaseInstance = 4425;

	// Read the caller's bytecode in place. A surface's pixel stage can be hundreds of thousands of words.
	static ReadOnlySpan<uint> Words( ReadOnlySpan<byte> spirv )
	{
		if ( spirv.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian( spirv ) != 0x07230203 ) throw new InvalidDataException( "Not SPIR-V" );
		var words = MemoryMarshal.Cast<byte, uint>( spirv );
		if ( BitConverter.IsLittleEndian ) return words;
		var swapped = new uint[words.Length];
		BinaryPrimitives.ReverseEndianness( words, swapped );
		return swapped;
	}

	// A rewrite changes only a handful of instructions. Keep those edits in source order,
	// then copy the unchanged regions directly to the final bytecode in one pass.
	sealed class ModuleEdits
	{
		readonly List<(int At, int Remove, uint[] Insert)> edits = new();

		public void Replace( int at, int remove, uint[] insert ) => edits.Add( (at, remove, insert) );

		public byte[] Apply( ReadOnlySpan<uint> words, uint bound )
		{
			int count = words.Length;
			foreach ( var edit in edits ) count += edit.Insert.Length - edit.Remove;

			var bytes = new byte[checked(count * 4)];
			var result = MemoryMarshal.Cast<byte, uint>( bytes );
			var remaining = result;
			int start = 0;
			foreach ( var (at, remove, insert) in edits )
			{
				words[start..at].CopyTo( remaining );
				remaining = remaining[(at - start)..];
				insert.CopyTo( remaining );
				remaining = remaining[insert.Length..];
				start = at + remove;
			}

			words[start..].CopyTo( remaining );
			result[3] = bound;
			if ( !BitConverter.IsLittleEndian ) BinaryPrimitives.ReverseEndianness( result, result );
			return bytes;
		}
	}

	/// <summary>Reflect a SPIR-V module.</summary>
	public static SpirvReflection Read( ReadOnlySpan<byte> spirv )
	{
		var words = Words( spirv );

		var types = new Dictionary<uint, (int Op, int Start, int Count)>();
		var constants = new Dictionary<uint, uint>();
		var decorations = new Dictionary<uint, Dictionary<int, uint>>();
		var variables = new List<(uint Id, uint Type, int Storage)>();
		var entryPoints = new List<string>();
		var specialization = new List<uint>();
		var names = new Dictionary<uint, string>();
		var memberNames = new Dictionary<(uint, int), string>();
		var memberOffsets = new Dictionary<(uint, int), uint>();
		var matrixStrides = new Dictionary<(uint, int), uint>();
		var discards = false;

		for ( int i = 5; i < words.Length; )
		{
			var op = (int)(words[i] & 0xFFFF);
			var count = (int)(words[i] >> 16);
			if ( count == 0 || i + count > words.Length ) throw new InvalidDataException( "Malformed SPIR-V instruction" );

			switch ( op )
			{
				case OpEntryPoint:
					entryPoints.Add( ReadString( words, i + 3, i + count ) );
					break;
				case OpName:
					names[words[i + 1]] = ReadString( words, i + 2, i + count );
					break;
				case OpMemberName:
					memberNames[(words[i + 1], (int)words[i + 2])] = ReadString( words, i + 3, i + count );
					break;
				case OpMemberDecorate when count > 4 && words[i + 3] == DecorationOffset:
					memberOffsets[(words[i + 1], (int)words[i + 2])] = words[i + 4];
					break;
				case OpMemberDecorate when count > 4 && words[i + 3] == DecorationMatrixStride:
					matrixStrides[(words[i + 1], (int)words[i + 2])] = words[i + 4];
					break;
				case OpDecorate:
					var target = words[i + 1];
					var decoration = (int)words[i + 2];
					if ( !decorations.TryGetValue( target, out var set ) ) decorations[target] = set = new();
					set[decoration] = count > 3 ? words[i + 3] : 1;
					if ( decoration == DecorationSpecId ) specialization.Add( words[i + 3] );
					break;
				case OpTypeVoid or OpTypeBool or OpTypeInt or OpTypeFloat or OpTypeVector or OpTypeMatrix or OpTypeImage or OpTypeSampler
					or OpTypeSampledImage or OpTypeArray or OpTypeRuntimeArray or OpTypeStruct or OpTypePointer:
					types[words[i + 1]] = (op, i + 2, count - 2);
					break;
				case OpConstant:
					constants[words[i + 2]] = words[i + 3];
					break;
				case OpVariable:
					variables.Add( (words[i + 2], words[i + 1], (int)words[i + 3]) );
					break;
				case OpKill or OpTerminateInvocation or OpDemoteToHelperInvocation:
					discards = true;
					break;
			}

			i += count;
		}

		var bindings = new List<SpirvBinding>();
		var inputs = new List<SpirvInput>();
		var outputs = new List<SpirvInput>();
		var blocks = new List<SpirvBlock>();
		var readsInstanceIndex = false;
		var readsDrawIds = false;
		foreach ( var (id, pointerType, storage) in variables )
		{
			decorations.TryGetValue( id, out var decorated );
			var pointee = words[types[pointerType].Start + 1];

			if ( storage == StorageInput )
			{
				if ( decorated is not null && decorated.TryGetValue( DecorationBuiltIn, out var inBuiltIn ) && inBuiltIn is BuiltInInstanceIndex or BuiltInBaseInstance ) readsInstanceIndex = true;
				if ( decorated is not null && decorated.TryGetValue( DecorationBuiltIn, out var drawBuiltIn ) && drawBuiltIn is BuiltInBaseVertex or BuiltInBaseInstance ) readsDrawIds = true;
				if ( decorated is null || !decorated.TryGetValue( DecorationLocation, out var location ) || decorated.ContainsKey( DecorationBuiltIn ) ) continue;
				inputs.Add( Input( (int)location, pointee, types, words ) );
				continue;
			}

			if ( storage == StorageOutput )
			{
				if ( decorated is not null && decorated.TryGetValue( DecorationBuiltIn, out var builtIn ) && builtIn is BuiltInFragDepth or BuiltInSampleMask ) discards = true;
				if ( decorated is null || !decorated.TryGetValue( DecorationLocation, out var location ) || decorated.ContainsKey( DecorationBuiltIn ) ) continue;
				outputs.Add( Input( (int)location, pointee, types, words ) );
				continue;
			}

			if ( decorated is null || !decorated.TryGetValue( DecorationDescriptorSet, out var descriptorSet ) || !decorated.TryGetValue( DecorationBinding, out var binding ) ) continue;

			// Arrays: a length, or 0 for a runtime (bindless) array
			var arrayCount = 1;
			var element = pointee;
			var (elementOp, elementStart, _) = types[element];
			if ( elementOp is OpTypeArray or OpTypeRuntimeArray )
			{
				arrayCount = elementOp == OpTypeArray ? (int)constants.GetValueOrDefault( words[elementStart + 1] ) : 0;
				element = words[elementStart];
				(elementOp, elementStart, _) = types[element];
			}

			BindingType type;
			var dimension = SpirvImageDimension.None;
			switch ( elementOp )
			{
				case OpTypeStruct:
					decorations.TryGetValue( element, out var structDecorations );
					type = storage == StorageBuffer || (structDecorations?.ContainsKey( DecorationBufferBlock ) ?? false) ? BindingType.StorageBuffer : BindingType.UniformBuffer;
					break;
				case OpTypeImage:
					dimension = (SpirvImageDimension)words[elementStart + 1];
					var arrayed = words[elementStart + 3] != 0;
					if ( arrayed ) dimension = dimension == SpirvImageDimension.Cube ? SpirvImageDimension.CubeArray : dimension == SpirvImageDimension.Texture2D ? SpirvImageDimension.Texture2DArray : dimension;

					// Texture2DMS: only a multisampled texture binds there, and only there
					else if ( dimension == SpirvImageDimension.Texture2D && words[elementStart + 4] != 0 ) dimension = SpirvImageDimension.Texture2DMS;
					type = words[elementStart + 5] == 2 ? BindingType.StorageTexture : BindingType.SampledTexture;
					break;
				case OpTypeSampler:
					type = BindingType.Sampler;
					break;
				default:
					throw new InvalidDataException( $"SPIR-V binding {descriptorSet}.{binding} of a type Borealis.Vulkan can't bind (op {elementOp})" );
			}

			if ( storage != StorageUniformConstant && storage != StorageUniform && storage != StorageBuffer ) continue;

			// A structured buffer's element size: the stride of the runtime array its block ends with
			var elementStride = 0;
			if ( type == BindingType.StorageBuffer && elementOp == OpTypeStruct && types[element].Count > 0 )
			{
				var last = words[elementStart + types[element].Count - 1];
				if ( types.TryGetValue( last, out var lastType ) && lastType.Op == OpTypeRuntimeArray && decorations.TryGetValue( last, out var lastDecorations ) && lastDecorations.TryGetValue( DecorationArrayStride, out var stride ) )
					elementStride = (int)stride;
			}

			bindings.Add( new SpirvBinding( (int)descriptorSet, (int)binding, type, arrayCount, dimension ) { ElementStride = elementStride } );

			// A uniform buffer's members, in declaration order
			if ( type == BindingType.UniformBuffer && elementOp == OpTypeStruct )
			{
				var memberCount = types[element].Count;
				var members = new SpirvMember[memberCount];
				for ( int m = 0; m < memberCount; m++ )
				{
					var memberType = words[elementStart + m];
					var size = SizeOf( memberType, types, words, constants, decorations, matrixStrides.GetValueOrDefault( (element, m) ) );
					members[m] = new SpirvMember( memberNames.GetValueOrDefault( (element, m) ), (int)memberOffsets.GetValueOrDefault( (element, m) ), size );
				}

				blocks.Add( new SpirvBlock( (int)descriptorSet, (int)binding, names.GetValueOrDefault( element ) ?? names.GetValueOrDefault( id ), members ) );
			}
		}

		bindings.Sort( ( a, b ) => a.Set != b.Set ? a.Set.CompareTo( b.Set ) : a.Binding.CompareTo( b.Binding ) );
		inputs.Sort( ( a, b ) => a.Location.CompareTo( b.Location ) );
		outputs.Sort( ( a, b ) => a.Location.CompareTo( b.Location ) );
		blocks.Sort( ( a, b ) => a.Set != b.Set ? a.Set.CompareTo( b.Set ) : a.Binding.CompareTo( b.Binding ) );
		return new SpirvReflection( bindings, inputs, outputs, entryPoints, specialization, blocks, discards, readsInstanceIndex, readsDrawIds );
	}

	/// <summary>A member type's size in bytes as laid out: scalars by width, vectors by count, matrices by stride, arrays by stride; 0 if unknown.</summary>
	static int SizeOf( uint type, Dictionary<uint, (int Op, int Start, int Count)> types, ReadOnlySpan<uint> words, Dictionary<uint, uint> constants, Dictionary<uint, Dictionary<int, uint>> decorations, uint matrixStride )
	{
		if ( !types.TryGetValue( type, out var t ) ) return 0;
		switch ( t.Op )
		{
			case OpTypeBool:
				return 4;
			case OpTypeInt or OpTypeFloat:
				return (int)words[t.Start] / 8;
			case OpTypeVector:
				return SizeOf( words[t.Start], types, words, constants, decorations, 0 ) * (int)words[t.Start + 1];
			case OpTypeMatrix:
				var columns = (int)words[t.Start + 1];
				return matrixStride != 0 ? (int)matrixStride * columns : SizeOf( words[t.Start], types, words, constants, decorations, 0 ) * columns;
			case OpTypeArray:
				var length = (int)constants.GetValueOrDefault( words[t.Start + 1] );
				var stride = decorations.TryGetValue( type, out var arrayDecorations ) && arrayDecorations.TryGetValue( DecorationArrayStride, out var s ) ? (int)s : SizeOf( words[t.Start], types, words, constants, decorations, matrixStride );
				return stride * length;
			default:
				return 0;
		}
	}

	static SpirvInput Input( int location, uint type, Dictionary<uint, (int Op, int Start, int Count)> types, ReadOnlySpan<uint> words )
	{
		var (op, start, _) = types[type];
		var components = 1;
		if ( op == OpTypeVector )
		{
			components = (int)words[start + 1];
			(op, start, _) = types[words[start]];
		}

		var kind = op switch
		{
			OpTypeFloat => SpirvScalar.Float,
			OpTypeInt => words[start + 1] != 0 ? SpirvScalar.Int : SpirvScalar.UInt,
			_ => SpirvScalar.Float,
		};

		return new SpirvInput( location, kind, components );
	}

	const int OpCopyMemory = 63, OpCopyMemorySized = 64, OpFunctionCall = 57, OpAccessChain = 65, OpInBoundsAccessChain = 66, OpPtrAccessChain = 67;
	const int OpDecorateId = 332, OpDecorateString = 5632, StorageOutput = 3, StoragePrivate = 6;

	/// <summary>
	/// <paramref name="spirv"/> with its stage outputs at <paramref name="locations"/> (a bit per location) made private
	/// variables: what the shader writes there goes nowhere, and it has no output there for a pipeline's targets to
	/// match. Null when it has no output there, or one is reached other than by whole loads and stores (an access chain),
	/// which this doesn't rewrite.
	/// </summary>
	public static byte[] WithoutOutputs( ReadOnlySpan<byte> spirv, uint locations )
	{
		var words = Words( spirv );

		// Locations, output variables and pointer types
		var located = new Dictionary<uint, uint>();
		var outputs = new Dictionary<uint, uint>();
		var pointers = new Dictionary<uint, (uint Storage, uint Pointee, int At)>();
		for ( int i = 5; i < words.Length; )
		{
			var op = (int)(words[i] & 0xFFFF);
			var count = (int)(words[i] >> 16);
			if ( count == 0 || i + count > words.Length ) throw new InvalidDataException( "Malformed SPIR-V instruction" );
			if ( op == OpDecorate && count > 3 && words[i + 2] == DecorationLocation ) located[words[i + 1]] = words[i + 3];
			else if ( op == OpTypePointer && count >= 4 ) pointers[words[i + 1]] = (words[i + 2], words[i + 3], i);
			else if ( op == OpVariable && count >= 4 && words[i + 3] == StorageOutput ) outputs[words[i + 2]] = words[i + 1];
			i += count;
		}

		var demoted = new HashSet<uint>();
		foreach ( var (variable, _) in outputs )
		{
			if ( located.TryGetValue( variable, out var location ) && location < 32 && (locations & (1u << (int)location)) != 0 ) demoted.Add( variable );
		}

		if ( demoted.Count == 0 ) return null;

		// Only whole loads and stores reach them: an access chain's pointer would keep the output storage class
		for ( int i = 5; i < words.Length; )
		{
			var op = (int)(words[i] & 0xFFFF);
			var count = (int)(words[i] >> 16);
			var reached = op switch
			{
				OpAccessChain or OpInBoundsAccessChain or OpPtrAccessChain => count > 3 && demoted.Contains( words[i + 3] ),
				OpCopyMemory or OpCopyMemorySized => count > 2 && (demoted.Contains( words[i + 1] ) || demoted.Contains( words[i + 2] )),
				_ => false,
			};
			for ( int w = 4; op == OpFunctionCall && w < count; w++ ) reached |= demoted.Contains( words[i + w] );
			if ( reached ) return null;
			i += count;
		}

		// A private pointer to each one's type: the module's own, or one added after its output pointer type
		var bound = words[3];
		var privateOf = new Dictionary<uint, uint>();
		var added = new Dictionary<int, List<(uint Id, uint Pointee)>>();
		foreach ( var variable in demoted )
		{
			var type = outputs[variable];
			if ( privateOf.ContainsKey( type ) ) continue;
			var pointee = pointers[type].Pointee;
			uint found = 0;
			foreach ( var (id, pointer) in pointers )
			{
				if ( pointer.Storage == StoragePrivate && pointer.Pointee == pointee ) found = id;
			}

			if ( found == 0 )
			{
				found = bound++;
				if ( !added.TryGetValue( pointers[type].At, out var list ) ) added[pointers[type].At] = list = new();
				list.Add( (found, pointee) );
			}

			privateOf[type] = found;
		}

		// SPIR-V before 1.4 lists only inputs and outputs in an entry point's interface; from 1.4 every global it uses
		var listsPrivate = words[1] >= 0x00010400;
		var edits = new ModuleEdits();
		for ( int i = 5; i < words.Length; )
		{
			var op = (int)(words[i] & 0xFFFF);
			var count = (int)(words[i] >> 16);
			var instruction = words.Slice( i, count );
			i += count;

			if ( op is OpDecorate or OpDecorateId or OpDecorateString && demoted.Contains( instruction[1] ) )
			{
				edits.Replace( i - count, count, [] );
				continue;
			}

			if ( op == OpVariable && demoted.Contains( instruction[2] ) )
			{
				var variable = instruction.ToArray();
				variable[1] = privateOf[variable[1]];
				variable[3] = StoragePrivate;
				edits.Replace( i - count, count, variable );
				continue;
			}

			if ( op == OpEntryPoint && !listsPrivate )
			{
				// The name's words end with the one holding its terminating zero; the interface ids follow
				var name = 3;
				while ( name < count && (instruction[name] & 0xFF000000) != 0 && (instruction[name] & 0xFF0000) != 0 && (instruction[name] & 0xFF00) != 0 && (instruction[name] & 0xFF) != 0 ) name++;
				var kept = new List<uint>( count );
				kept.AddRange( instruction[..Math.Min( name + 1, count )] );
				for ( int w = name + 1; w < count; w++ )
				{
					if ( !demoted.Contains( instruction[w] ) ) kept.Add( instruction[w] );
				}

				kept[0] = (uint)kept.Count << 16 | (uint)op;
				edits.Replace( i - count, count, kept.ToArray() );
				continue;
			}

			if ( op == OpTypePointer && added.TryGetValue( i - count, out var pointerTypes ) )
			{
				foreach ( var (id, pointee) in pointerTypes ) edits.Replace( i, 0, [4u << 16 | OpTypePointer, id, StoragePrivate, pointee] );
			}
		}

		return edits.Apply( words, bound );
	}

	static string ReadString( ReadOnlySpan<uint> words, int start, int end )
	{
		if ( BitConverter.IsLittleEndian )
		{
			var text = MemoryMarshal.AsBytes( words[start..end] );
			var zero = text.IndexOf( (byte)0 );
			return Encoding.UTF8.GetString( zero < 0 ? text : text[..zero] );
		}

		var bytes = new List<byte>();
		for ( int i = start; i < end; i++ )
		{
			for ( int b = 0; b < 4; b++ )
			{
				var c = (byte)(words[i] >> (8 * b));
				if ( c == 0 ) return Encoding.UTF8.GetString( CollectionsMarshal.AsSpan( bytes ) );
				bytes.Add( c );
			}
		}

		return Encoding.UTF8.GetString( CollectionsMarshal.AsSpan( bytes ) );
	}
}

/// <summary>
/// A descriptor binding: set, binding, what it is and how many (0 for a runtime array).
/// </summary>
public readonly record struct SpirvBinding( int Set, int Binding, BindingType Type, int Count, SpirvImageDimension Dimension )
{
	/// <summary>A structured buffer's element size in bytes (its runtime array's stride); 0 for other bindings, or where unknown.</summary>
	public int ElementStride { get; init; }
}

/// <summary>
/// A uniform buffer: its set, binding, name (null where stripped) and members.
/// </summary>
public sealed record SpirvBlock( int Set, int Binding, string Name, SpirvMember[] Members );

/// <summary>
/// A uniform buffer member: its name (null where stripped), byte offset and size.
/// </summary>
public readonly record struct SpirvMember( string Name, int Offset, int Size );

/// <summary>
/// A stage input: its location, component type and count.
/// </summary>
public readonly record struct SpirvInput( int Location, SpirvScalar Kind, int Components );

/// <summary>
/// A stage input's component type.
/// </summary>
public enum SpirvScalar
{
	/// <summary>32-bit float.</summary>
	Float,
	/// <summary>32-bit signed integer.</summary>
	Int,
	/// <summary>32-bit unsigned integer.</summary>
	UInt,
}

/// <summary>
/// An image binding's shape (SPIR-V's <c>Dim</c>, with arrayed 2D and cube folded in).
/// </summary>
public enum SpirvImageDimension
{
#pragma warning disable CS1591
	Texture1D = 0,
	Texture2D = 1,
	Texture3D = 2,
	Cube = 3,
	Rect = 4,
	Buffer = 5,
	SubpassData = 6,
	Texture2DArray = 100,
	CubeArray = 101,
	Texture2DMS = 102,
	None = -1,
#pragma warning restore CS1591
}
