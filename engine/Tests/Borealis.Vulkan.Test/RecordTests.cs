using Borealis.Backend;
using Borealis.Content;
using Borealis.Slang;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// The records Borealis writes into GPU buffers (<c>sbox/records.slangh</c>): the C# structs and HLSL offsets generated from
/// them are current, the structs match their definitions, and a struct or file that drifts from them is caught.
/// See docs/reference/borealis-records.md. No device: Slang's reflection alone.
/// </summary>
[TestClass]
public class RecordTests
{
	static string Core => ContentFiles.FindGame().Roots.FirstOrDefault();

	static string Shaders => Path.Combine( Core, "shaders" );

	static string Engine => Path.GetFullPath( Path.Combine( Core, "..", "..", "engine" ) );

	static SlangCompiler Compiler()
	{
		if ( Core is null ) Missing.Content( "No game content" );
		var bin = EngineFolders.NativeIn( Path.GetDirectoryName( Core ) );
		if ( !File.Exists( Path.Combine( bin, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );
		return new SlangCompiler( bin, [Shaders] );
	}

	static string Normal( string text ) => text.Replace( "\r\n", "\n", StringComparison.Ordinal );

	// Captured from the first Borealis release. New records are fine. Existing shaders have
	// these byte offsets, element types and table strides baked into their instructions.
	[TestMethod]
	public void AbiFourRecordsKeepTheirShippedLayouts()
	{
		Assert.AreEqual( 4, Borealis.Shaders.ShaderFile.AbiVersion, "Define compatibility for the new ABI before changing the runtime." );
		var definitions = Compiler().ReflectRecords();

		static string Describe( RecordField field )
		{
			var type = field.Struct ?? field.Kind.ToString().ToLowerInvariant() + (field.Components > 1 ? field.Components.ToString() : "");
			var array = field.ArrayLength > 0 ? $"[{field.ArrayLength}]" : "";
			return $"{field.Offset} {type} {field.Name}{array}";
		}

		void Check( string name, int stride, string fields )
		{
			var record = definitions.Record( name );
			Assert.IsNotNull( record, name );
			Assert.AreEqual( stride, record.Size, name );
			Assert.AreEqual( fields, string.Join( "; ", record.Fields.Select( Describe ) ), name );
		}

		Check( "DrawRecord", 32, "0 uint Geometry; 4 uint VertexMaterial; 8 uint PixelMaterial; 12 uint Flags; 16 uint FirstIndex; 20 uint IndexCount; 24 int BaseVertex; 28 int IndexPage" );
		Check( "GeometryRecord", 32, "0 uint Semantics[8]" );
		Check( "GeometryStream", 16, "0 uint Page; 4 uint Offset; 8 uint Format; 12 uint Count" );
		Check( "InstanceRecord", 8, "0 uint Transform; 4 uint Draw" );
		Check( "LightingRecord", 160, "0 float4 LightmapUvScale; 16 uint LightmapTextureIndices[4]; 32 uint SecondLightmapTextureIndices[4]; 48 float4 ProbeVolumeWorldToLocal[3]; 96 float4 ProbeVolumeLayer0TextureMin; 112 float4 ProbeVolumeLayer0TextureMax; 128 float4 ProbeVolumeColor; 144 uint ProbeVolumeTextureIndices[4]" );
		Check( "CullViewRecord", 176, "0 float4 Planes[6]; 96 float4 CameraAndThreshold; 112 uint Flags; 116 uint KeepsSmallMeshes; 120 uint SettledStamp; 124 uint RestlessStamp; 128 float4 LodCamera; 144 float LodWidth; 148 uint LodTexels; 152 uint LodMode; 156 float LodUnits; 160 uint ReceiverMask; 164 uint ReceiverMaskAt; 168 uint Reserved0; 172 uint Reserved1" );
		Check( "ReceiverMaskHeader", 80, "0 float4 RowX; 16 float4 RowY; 32 float4 Sphere0; 48 float4 Sphere1; 64 float Margin; 68 uint Culls; 72 uint Reserved0; 76 uint Reserved1" );
		Check( "FragmentRecord", 32, "0 float3 Center; 12 uint Draw; 16 float3 Extents; 28 uint Instance" );
		Check( "ResidentMeshHeader", 32, "0 uint Lods; 4 float SwitchDistances[7]" );
		Check( "ResidentMeshRecord", 32, "0 float3 Center; 12 float LodScale; 16 float3 Extents; 28 uint Transform" );
		Check( "BatchRecord", 32, "0 uint First; 4 uint Count; 8 uint Transform; 12 uint Run; 16 uint FirstVisibility; 20 uint Moved; 24 uint Flags; 28 uint FirstVertexBit" );
		Check( "MultiDraw", 8, "0 uint FirstSlot; 4 uint Count" );
		Check( "ListedArguments", 16, "0 uint GroupsX; 4 uint GroupsY; 8 uint GroupsZ; 12 uint Entries" );
		Check( "ListedFragment", 32, "0 uint Transform; 4 uint Draw; 8 uint VertexBase; 12 uint Run; 16 uint CompactRun; 20 uint Reserved0; 24 uint Reserved1; 28 uint Fragment" );
		Check( "MeshletRun", 16, "0 uint Page; 4 uint First; 8 uint Count; 12 uint Global" );
		Check( "MeshletRecord", 32, "0 float3 Center; 12 uint FirstTriangle; 16 float3 Extents; 28 uint TriangleCount" );
		Check( "MeshletLocalRecord", 16, "0 uint Data; 4 uint Triangles; 8 uint Vertices; 12 uint VertexCount" );
		Check( "LodLevel", 16, "0 uint FirstIndex; 4 uint IndexCount; 8 uint Draw; 12 uint Reserved" );
		Check( "LodRecord", 128, "0 uint Levels; 4 uint ClusterDraw; 8 float Errors[6]; 32 LodLevel Level[6]" );
		Check( "HiZCandidates", 32, "0 uint GroupsX; 4 uint GroupsY; 8 uint GroupsZ; 12 uint Count; 16 uint Occluded; 20 uint OccludedIndices; 24 uint CandidateIndices; 28 uint Reserved2" );
		Check( "HiZCandidate", 64, "0 float3 Center; 12 uint Transform; 16 float3 Extents; 28 uint Draw; 32 uint FirstIndex; 36 uint IndexCount; 40 uint BaseVertex; 44 uint VertexBase; 48 uint Fragment; 52 uint Run; 56 uint CompactRun; 60 uint Meshlets" );
		Check( "ResidentCullItem", 32, "0 uint FirstEntry; 4 uint Entries; 8 uint Records; 12 uint EntryMap; 16 uint FirstView; 20 uint Views; 24 uint EntryRecords; 28 uint Headers" );
		Check( "ResidentCullEntry", 8, "0 uint Batch; 4 uint Element" );
		Check( "ResidentCullEntryRecord", 48, "0 float3 Center; 12 uint Transform; 16 float3 Extents; 28 uint Draw; 32 uint FirstIndex; 36 uint IndexCount; 40 uint BaseVertex; 44 uint Last" );
		Check( "ResidentCullView", 32, "0 uint View; 4 uint Instances; 8 uint Commands; 12 uint Runs; 16 uint FirstInstance; 20 uint FragmentWords; 24 uint Listed; 28 uint Flags" );
	}

	/// <summary>Records.g.cs and sbox/record_offsets.slangh are what the definitions make now.</summary>
	[TestMethod]
	public void GeneratedFilesAreCurrent()
	{
		var definitions = Compiler().ReflectRecords();
		Assert.IsTrue( definitions.Records.Count >= 22, $"{definitions.Records.Count} records" );
		const string stale = "is stale: run ShaderCompiler -records in the game folder (build-shaders does)";
		Assert.AreEqual( Normal( RecordWriter.CSharp( definitions, "Borealis.Backend" ) ), Normal( File.ReadAllText( Path.Combine( Engine, RecordWriter.CSharpFile ) ) ), $"{RecordWriter.CSharpFile} {stale}" );
		Assert.AreEqual( Normal( RecordWriter.Hlsl( definitions ) ), Normal( File.ReadAllText( Path.Combine( Shaders, RecordWriter.HlslFile ) ) ), $"{RecordWriter.HlslFile} {stale}" );
		Assert.AreEqual( definitions.Hash, RecordDefinitionsHash.Value );
	}

	/// <summary>Every definition has its C# struct in Borealis.Backend, laid out as Slang reflects it; and the layouts are what the shaders read.</summary>
	[TestMethod]
	public void StructsMatchTheirDefinitions()
	{
		var definitions = Compiler().ReflectRecords();
		var problems = new List<string>();
		foreach ( var record in definitions.Records )
		{
			var type = typeof( BackendDevice ).Assembly.GetType( $"Borealis.Backend.{record.Name}" );
			if ( type is null ) problems.Add( $"{record.Name} has no struct" );
			else problems.AddRange( RecordWriter.Compare( record, type ) );
		}

		Assert.AreEqual( 0, problems.Count, string.Join( "\n", problems ) );

		// The layout rule: fields in order, four-byte aligned, no padding, as ByteAddressBuffer.Load<T> reads
		var view = definitions.Record( "CullViewRecord" );
		Assert.AreEqual( 176, view.Size );
		Assert.AreEqual( 96, view.Field( "CameraAndThreshold" ).Offset );
		Assert.AreEqual( 16, view.Field( "Planes" ).Stride );
		var entry = definitions.Record( "ResidentCullEntryRecord" );
		Assert.AreEqual( 12, entry.Field( "Transform" ).Offset );
		Assert.AreEqual( 48, entry.Size );
		Assert.AreEqual( 32, definitions.Record( "DrawRecord" ).Size );
		Assert.AreEqual( GpuDrivenTables.DrawStride, DrawRecord.Size );
		Assert.AreEqual( GpuDrivenTables.InstanceStride, InstanceRecord.Size );

		// Records that share a table share its stride: fragments, resident mesh headers and meshes, a mesh's draw list's words
		Assert.AreEqual( GpuDrivenTables.FragmentStride, FragmentRecord.Size );
		Assert.AreEqual( GpuDrivenTables.FragmentStride, ResidentMeshHeader.Size );
		Assert.AreEqual( GpuDrivenTables.FragmentStride, ResidentMeshRecord.Size );
		Assert.AreEqual( Borealis.Backend.Lods.LodStore.RecordBytes, LodRecord.Size );
		Assert.AreEqual( Borealis.Backend.Meshlets.MeshletStore.RunBytes, MeshletRun.Size );
		Assert.AreEqual( Borealis.Backend.Meshlets.MeshletSet.RecordBytes, MeshletRecord.Size );
		Assert.AreEqual( Borealis.Backend.Meshlets.MeshletStore.LocalRecordBytes, MeshletLocalRecord.Size );
		Assert.AreEqual( 32, GeometryRecord.Size, "a geometry record's head holds a bit for each of 256 semantics" );

		// A record inside a record: the LOD record's levels, after its header
		var lod = definitions.Record( "LodRecord" );
		Assert.AreEqual( "LodLevel", lod.Field( "Level" ).Struct );
		Assert.AreEqual( 32, lod.Field( "Level" ).Offset );
		Assert.AreEqual( 128, lod.Size );
	}

	/// <summary>
	/// The lighting record is two constant buffers' bytes as vfx packs them (GpuDrivenTables.Lighting copies them, the native
	/// GPU-driven wrapper reads them at their packoffsets): its fields are where a lit shader's reflection (surface_test_rock's)
	/// puts their members, the probe volume's buffer after the baked lighting's.
	/// </summary>
	[TestMethod]
	public void LightingRecordIsItsConstantBuffers()
	{
		var path = Path.Combine( Fixtures.CompiledShaderRoot ?? Core, "shaders", "surface_test_rock.shader_c" );
		if ( !File.Exists( path ) || Fixtures.IsLfsPointer( path ) ) Missing.Content( "surface_test_rock.shader isn't compiled (or is a Git LFS pointer)" );
		var shader = Borealis.Source2.Shaders.Source2ShaderReader.Load( path );
		var buffers = shader.Programs.Where( p => p is not null ).SelectMany( p => p.ConstantBuffers ).ToArray();
		var record = Compiler().ReflectRecords().Record( "LightingRecord" );

		(string Buffer, int At, (string Member, string Field)[] Members)[] parts =
		[
			("BakedLightingConstantBuffer_t", 0, [("g_vLightmapUvScale", "LightmapUvScale"), ("g_nLightmapTextureIndices", "LightmapTextureIndices"), ("g_nLightmapTextureIndices2", "SecondLightmapTextureIndices")]),
			("PerBatchLightProbeVolumeConstantBuffer_t", record.Field( "ProbeVolumeWorldToLocal" ).Offset, [("MatLightProbeVolumeWorldToLocal", "ProbeVolumeWorldToLocal"), ("LightProbeVolumeLayer0TextureMin", "ProbeVolumeLayer0TextureMin"),
				("LightProbeVolumeLayer0TextureMax", "ProbeVolumeLayer0TextureMax"), ("LightProbeVolumeColor", "ProbeVolumeColor"), ("LightProbeVolumeTextureIndices", "ProbeVolumeTextureIndices")]),
		];

		var problems = new List<string>();
		var end = 0;
		foreach ( var (name, at, members) in parts )
		{
			var buffer = buffers.FirstOrDefault( b => b.Name == name && b.Members is { Length: > 0 } );
			if ( buffer is null )
			{
				problems.Add( $"surface_test_rock.shader has no {name}" );
				continue;
			}

			if ( at != end ) problems.Add( $"{name} starts at {at}, after {end} bytes" );
			end = at + buffer.Size;
			foreach ( var (member, fieldName) in members )
			{
				var reflected = buffer.Members.FirstOrDefault( m => m.Name == member );
				var field = record.Field( fieldName );
				if ( reflected.Name is null ) problems.Add( $"{name}.{member} isn't in its reflection" );
				else if ( at + reflected.Offset != field.Offset ) problems.Add( $"{name}.{member} is at {at + reflected.Offset}, LightingRecord.{fieldName} at {field.Offset}" );
				else if ( Math.Max( reflected.Rows, 1 ) * Math.Max( reflected.Columns, 1 ) * 4 * Math.Max( reflected.ArraySize, 1 ) > field.Size ) problems.Add( $"{name}.{member} is larger than LightingRecord.{fieldName}" );
			}

			foreach ( var reflected in buffer.Members )
			{
				if ( !members.Any( m => m.Member == reflected.Name ) ) problems.Add( $"{name}.{reflected.Name} has no field in LightingRecord" );
			}
		}

		if ( end != record.Size ) problems.Add( $"the buffers are {end} bytes, LightingRecord {record.Size}" );
		Assert.AreEqual( 0, problems.Count, string.Join( "\n", problems ) );
	}

	/// <summary>
	/// A deliberate mismatch is caught: definitions changed without regenerating (a field inserted, two swapped, one
	/// retyped) no longer match the structs this build has, the device refuses content whose definitions or offsets
	/// aren't the build's, and fields the C# side can't write are refused.
	/// </summary>
	[TestMethod]
	public void MismatchesAreCaught()
	{
		var compiler = Compiler();
		var text = Normal( File.ReadAllText( Path.Combine( Shaders, RecordDefinitions.File ) ) );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-records-{Environment.ProcessId}" );
		var sbox = Path.Combine( folder, "shaders", "sbox" );
		Directory.CreateDirectory( sbox );
		try
		{
			RecordDefinitions Changed( string from, string to )
			{
				Assert.IsTrue( text.Contains( from, StringComparison.Ordinal ), from );
				var path = Path.Combine( sbox, "records.slangh" );
				File.WriteAllText( path, text.Replace( from, to, StringComparison.Ordinal ) );
				return compiler.ReflectRecords( path );
			}

			// A field inserted: every field after it moves, and the record grows
			var inserted = Changed( "\tuint VertexMaterial;", "\tuint Inserted;\n\tuint VertexMaterial;" ).Record( "DrawRecord" );
			var problems = RecordWriter.Compare( inserted, typeof( DrawRecord ) );
			Assert.IsTrue( problems.Any( p => p.Contains( "the record DrawRecord 36", StringComparison.Ordinal ) ), string.Join( "\n", problems ) );
			Assert.IsTrue( problems.Any( p => p.Contains( "DrawRecord.Inserted has no field", StringComparison.Ordinal ) ), string.Join( "\n", problems ) );
			Assert.IsTrue( problems.Any( p => p.Contains( "DrawRecord.PixelMaterial is at 12", StringComparison.Ordinal ) ), string.Join( "\n", problems ) );

			// Two fields swapped: same size, each at the other's offset
			var swapped = Changed( "\tuint Transform;\n\t/// Its draw record's index.\n\tuint Draw;", "\tuint Draw;\n\t/// Its draw record's index.\n\tuint Transform;" ).Record( "InstanceRecord" );
			problems = RecordWriter.Compare( swapped, typeof( InstanceRecord ) );
			Assert.IsTrue( problems.Any( p => p.Contains( "InstanceRecord.Draw is at 0", StringComparison.Ordinal ) ), string.Join( "\n", problems ) );

			// A field retyped: same size and place, another kind
			var retyped = Changed( "\tfloat LodWidth;", "\tuint LodWidth;" ).Record( "CullViewRecord" );
			problems = RecordWriter.Compare( retyped, typeof( CullViewRecord ) );
			Assert.IsTrue( problems.Any( p => p.Contains( "CullViewRecord.LodWidth is UInt", StringComparison.Ordinal ) ), string.Join( "\n", problems ) );

			// The device's check at load: definitions that aren't the build's, then offsets not made from them
			var content = new ContentFiles( folder );
			Assert.ThrowsException<InvalidOperationException>( () => BackendDevice.CheckRecords( content ) );
			File.WriteAllText( Path.Combine( sbox, "records.slangh" ), text );
			Assert.ThrowsException<InvalidOperationException>( () => BackendDevice.CheckRecords( content ) );
			File.WriteAllText( Path.Combine( folder, "shaders", RecordWriter.HlslFile ), File.ReadAllText( Path.Combine( Shaders, RecordWriter.HlslFile ) ) );
			BackendDevice.CheckRecords( content );

			// What the C# side can't write
			Assert.ThrowsException<ShaderCompileException>( () => Changed( "\tuint LodTexels;", "\tbool LodTexels;" ) );
			Assert.ThrowsException<ShaderCompileException>( () => Changed( "\tuint LodTexels;", "\tuint2 LodTexels;" ) );
			Assert.ThrowsException<ShaderCompileException>( () => Changed( "\tuint SecondLightmapTextureIndices[4];", "\tuint LightmapTextureIndices2;" ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
