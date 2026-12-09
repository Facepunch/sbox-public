using Borealis.Source2.Shaders;
using System.Linq;
using System.Runtime.InteropServices;

namespace Borealis.Backend;

/// <summary>
/// Maps hand-filled constant buffer structs to shader declarations. Reflection checks member names, offsets and
/// sizes, and <see cref="CheckSize"/> checks the bound byte count in debug builds.
/// </summary>
internal static class HandFilledConstants
{
	public readonly record struct Entry( Type Struct, string Name, string MemberPrefix, string[] Shaders );

	public static readonly Entry[] All =
	[
		new( typeof( BackendContext.GpuDrivenConstants ), "BorealisGpuDriven_t", "g_nBorealis", ["shaders/passes/gpu_driven/borealis_gpu_driven_ids.shader", "shaders/passes/gpu_driven/borealis_ids_normals_cs.shader"] ),
		new( typeof( BackendContext.GpuDrivenCullConstants ), "BorealisGpuDrivenCull_t", "g_nCull", ["shaders/passes/gpu_driven/borealis_gpu_driven_cull_cs.shader", "shaders/passes/gpu_driven/borealis_gpu_driven_compact_cs.shader"] ),
		new( typeof( BackendContext.GpuDrivenMarkConstants ), "BorealisGpuDrivenMark_t", "g_nMark", ["shaders/passes/gpu_driven/borealis_gpu_driven_mark_cs.shader"] ),
		new( typeof( ResidentCullConstants ), "BorealisResidentCull_t", "g_nResident", ["shaders/passes/gpu_driven/borealis_resident_cull_cs.shader"] ),
		new( typeof( BackendContext.MeshletCullConstants ), "BorealisMeshletCull_t", "g_nMeshlet", ["shaders/passes/gpu_driven/borealis_meshlet_cull_cs.shader"] ),
		new( typeof( BackendContext.HiZConstants ), "BorealisHiZ_t", "g_nHiZ", ["shaders/passes/gpu_driven/borealis_hiz_cs.shader"] ),
		new( typeof( BackendContext.IdsNormalsConstants ), "BorealisIdsNormals_t", "g_nIds", ["shaders/passes/gpu_driven/borealis_ids_normals_cs.shader"] ),
		new( typeof( BackendContext.IdsViewConstants ), "BorealisIdsView_t", "g_nIdsView", ["shaders/passes/gpu_driven/borealis_ids_view_cs.shader"] ),
	];

	/// <summary>
	/// Compares shader members to struct fields after stripping the shader prefix. Reports missing fields, offset or
	/// size mismatches and buffers larger than the struct. Padding fields may be absent from the shader.
	/// </summary>
	public static List<string> Compare( Entry entry, ConstantBufferLayout layout )
	{
		var problems = new List<string>();
		var size = Marshal.SizeOf( entry.Struct );
		if ( layout.Size > size ) problems.Add( $"{layout.Name} is {layout.Size} bytes, {entry.Struct.Name} {size}" );

		var fields = entry.Struct.GetFields( System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance );
		foreach ( var member in layout.Members ?? [] )
		{
			var name = member.Name.StartsWith( entry.MemberPrefix, StringComparison.Ordinal ) ? member.Name[entry.MemberPrefix.Length..] : null;
			var field = name is null ? null : Array.Find( fields, f => f.Name == name );
			if ( field is null )
			{
				problems.Add( $"{layout.Name}.{member.Name} has no field in {entry.Struct.Name}" );
				continue;
			}

			var offset = (int)Marshal.OffsetOf( entry.Struct, field.Name );
			if ( offset != member.Offset ) problems.Add( $"{layout.Name}.{member.Name} is at {member.Offset}, {entry.Struct.Name}.{field.Name} at {offset}" );

			var bytes = Math.Max( member.Columns, 1 ) * Math.Max( member.Rows, 1 ) * 4 * Math.Max( member.ArraySize, 1 );
			var fieldBytes = Marshal.SizeOf( field.FieldType );
			if ( bytes != fieldBytes ) problems.Add( $"{layout.Name}.{member.Name} is {bytes} bytes, {entry.Struct.Name}.{field.Name} {fieldBytes}" );
		}

		foreach ( var field in fields )
		{
			if ( field.Name.StartsWith( "Pad", StringComparison.Ordinal ) ) continue;
			if ( !Array.Exists( layout.Members ?? [], m => m.Name == entry.MemberPrefix + field.Name ) ) problems.Add( $"{entry.Struct.Name}.{field.Name} isn't in {layout.Name}" );
		}

		return problems;
	}

	/// <summary>
	/// Checks compiled SPIR-V members by name when available, otherwise by offset. Fields omitted by the compiler can
	/// remain in the struct.
	/// </summary>
	public static List<string> CompareSpirv( Entry entry, SpirvBlock block, string where )
	{
		var problems = new List<string>();
		var size = Marshal.SizeOf( entry.Struct );
		var fields = entry.Struct.GetFields( System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance );
		foreach ( var member in block.Members )
		{
			if ( member.Offset + member.Size > size ) problems.Add( $"{where}: a member at {member.Offset} ({member.Size} bytes) is past the end of {entry.Struct.Name} ({size} bytes)" );

			System.Reflection.FieldInfo field;
			if ( !string.IsNullOrEmpty( member.Name ) )
			{
				var name = member.Name.StartsWith( entry.MemberPrefix, StringComparison.Ordinal ) ? member.Name[entry.MemberPrefix.Length..] : member.Name;
				field = Array.Find( fields, f => f.Name == name );
				if ( field is null )
				{
					problems.Add( $"{where}: {member.Name} has no field in {entry.Struct.Name}" );
					continue;
				}

				var offset = (int)Marshal.OffsetOf( entry.Struct, field.Name );
				if ( offset != member.Offset ) problems.Add( $"{where}: {member.Name} is at {member.Offset}, {entry.Struct.Name}.{field.Name} at {offset}" );
			}
			else
			{
				field = Array.Find( fields, f => (int)Marshal.OffsetOf( entry.Struct, f.Name ) == member.Offset );
				if ( field is null )
				{
					problems.Add( $"{where}: a member at {member.Offset} starts inside a field of {entry.Struct.Name}" );
					continue;
				}
			}

			var fieldBytes = Marshal.SizeOf( field.FieldType );
			if ( member.Size != 0 && member.Size != fieldBytes ) problems.Add( $"{where}: the member at {member.Offset} is {member.Size} bytes, {entry.Struct.Name}.{field.Name} {fieldBytes}" );
		}

		return problems;
	}

	static readonly Dictionary<string, int> Sizes = All.ToDictionary( e => e.Name, e => Marshal.SizeOf( e.Struct ) );

	/// <summary>In debug builds, validates the bound byte count against the struct size and the shader's required range.</summary>
	[System.Diagnostics.Conditional( "DEBUG" )]
	public static void CheckSize( ShaderStage stage, string name, int bytes )
	{
		if ( name is null || !Sizes.TryGetValue( name, out var size ) ) return;
		if ( bytes != size ) throw new InvalidOperationException( $"{name}: {bytes} bytes bound, its struct is {size}" );
		foreach ( var layout in stage?.Program.ConstantBuffers ?? [] )
		{
			if ( layout.Name == name && layout.Size > size ) throw new InvalidOperationException( $"{name}: {stage.Program.Shader?.Name} compiles it as {layout.Size} bytes, its struct is {size}" );
		}
	}
}
