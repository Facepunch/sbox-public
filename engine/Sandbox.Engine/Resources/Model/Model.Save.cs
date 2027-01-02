using NativeEngine;
using Sandbox.Resources;
using Borealis.Source2.Models;
using System.Collections.Immutable;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Sandbox;

partial class Model
{
	public byte[] SaveToVmdl()
	{
		using var writer = CreateWriter( render: false ) ?? throw new InvalidOperationException( $"Model {Name} was destroyed" );
		return writer.Write();
	}

	public async Task<byte[]> SaveToVmdlAsync()
	{
		return await Task.Run( SaveToVmdl );
	}

	/// <summary>
	/// Read the parts of a procedural model needed for drawing. Safe on a worker: this does not serialize physics.
	/// Builder meshes already have buffers in managed memory, so only their metadata goes through VMDL.
	/// Null once the model is destroyed.
	/// </summary>
	internal ModelFile ReadRenderModel( Func<string, byte[]> external )
	{
		if ( SaveMeshesToVmdl() is not { } saved ) return null;

		if ( BuilderMeshes is { } meshes )
			return ModelFile.ReadWithMeshBuffers( saved, external, i => meshes[i].SnapshotRenderBuffers(), i => (uint)i < (uint)meshes.Length ? meshes[i].RenderMorphs() : null );

		var weak = new WeakReference<Model>( this );
		return ModelFile.Read( saved, external, () => weak.TryGetTarget( out var alive ) ? alive.SaveMeshesToVmdl() : null );
	}

	byte[] SaveMeshesToVmdl()
	{
		using var writer = CreateWriter( render: true );
		return writer?.Write();
	}

	/// <summary>A writer of the whole model, or of only what the renderer reads from it. Null once the model is destroyed.</summary>
	internal VmdlWriter CreateWriter( bool render )
	{
		lock ( nativeLock )
		{
			if ( native.IsNull ) return null;
			return new VmdlWriter( this ) { WritePhysics = !render, WriteMeshBuffers = !render || BuilderMeshes is null };
		}
	}
}

/// <summary>Writes a model as a compiled file. It holds its own handle, so the model can be destroyed while it writes.</summary>
sealed class VmdlWriter : IDisposable
{
	const ushort RESOURCE_VERSION = 1;

	const uint RESOURCE_BLOCK_ID_MDAT = 0x5441444D; // 'MDAT'
	const uint RESOURCE_BLOCK_ID_MBUF = 0x4655424D; // 'MBUF'
	const uint RESOURCE_BLOCK_ID_MRPH = 0x4850524D; // 'MRPH'
	const uint RESOURCE_BLOCK_ID_CTRL = 0x4C525443; // 'CTRL'
	const uint RESOURCE_BLOCK_ID_ASEQ = 0x51455341; // 'ASEQ'
	const uint RESOURCE_BLOCK_ID_AGRP = 0x50524741; // 'AGRP'
	const uint RESOURCE_BLOCK_ID_ANIM = 0x4D494E41; // 'ANIM'
	const uint RESOURCE_BLOCK_ID_PHYS = 0x53594850; // 'PHYS'

	readonly IModel _native;
	readonly MeshBuffers[] _meshes;
	readonly ImmutableArray<Material> _materials;
	readonly ResourceWriter _resource;

	/// <summary>Whether the physics block is written (the renderer leaves it out).</summary>
	public bool WritePhysics { get; init; } = true;

	/// <summary>Whether the resource includes mesh buffers, or the renderer supplies them separately.</summary>
	public bool WriteMeshBuffers { get; init; } = true;

	public VmdlWriter( Model model )
	{
		_meshes = model.BuilderMeshes;
		_materials = model.Materials;
		_native = model.native.CopyStrongHandle();

		_resource = new ResourceWriter
		{
			ResourceVersion = RESOURCE_VERSION
		};
	}

	public void Dispose() => _native.DestroyStrongHandle();

	public byte[] Write()
	{
		WriteExternalReferences();

		var physBlock = WritePhysics ? WritePHYSBlock() : -1;

		WriteCTRLBlock( physBlock );
		WriteDATABlock();
		return _resource.ToArray();
	}

	void WriteExternalReferences()
	{
		foreach ( var material in _materials )
		{
			if ( material.IsValid() )
				_resource.AddExternalReference( material.ResourcePath );
		}
	}

	void WriteCTRLBlock( int physBlock )
	{
		var ctrl = KeyValues3.Create();

		try
		{
			var embeddedMeshes = ctrl.FindOrCreateMember( "embedded_meshes" );
			embeddedMeshes.SetToEmptyArray();

			var meshCount = _native.GetNumMeshes();
			for ( int i = 0; i < meshCount; i++ ) WriteEmbeddedMesh( embeddedMeshes, i );

			if ( physBlock >= 0 )
			{
				var embeddedPhysics = ctrl.FindOrCreateMember( "embedded_physics" );
				embeddedPhysics.SetToEmptyTable();
				embeddedPhysics.SetMemberInt( "phys_data_block", physBlock );
			}

			_resource.RegisterAdditionalBlock( RESOURCE_BLOCK_ID_CTRL, ctrl.Save() );
		}
		finally
		{
			ctrl.DeleteThis();
		}
	}

	void WriteEmbeddedMesh( KeyValues3 array, int meshIndex )
	{
		var vbibBlock = WriteMeshBuffers ? WriteVBIBBlock( meshIndex ) : -1;
		var mdatBlock = WriteMDATBlock( meshIndex );

		var mesh = array.ArrayAddToTail();
		mesh.SetToEmptyTable();
		mesh.SetMemberString( "name", $"mesh#{meshIndex}" );
		mesh.SetMemberInt( "mesh_index", meshIndex );
		mesh.SetMemberInt( "data_block", mdatBlock );
		mesh.SetMemberInt( "vbib_block", vbibBlock );
	}

	int WriteVBIBBlock( int meshIndex )
	{
		// A model made in code keeps its buffers in its meshes
		if ( _meshes is { } built )
		{
			if ( (uint)meshIndex >= (uint)built.Length ) return -1;
			return RegisterMeshBuffers( _resource, built[meshIndex] );
		}

		var bytes = MeshGlue.SerializeMeshBuffers( _native, meshIndex );
		return bytes is not { Length: > 0 } ? -1 : _resource.RegisterAdditionalBlock( RESOURCE_BLOCK_ID_MBUF, bytes );
	}

	const int BufferDataSize = 24; // RenderMeshBufferData_t
	const int LayoutFieldSize = 56; // RenderMeshInputLayoutField_t
	const int SemanticNameSize = 32;

	/// <summary>
	/// A mesh's buffers as a <c>VBIBBlockHeader_t</c> laid out the way native's <c>SerializeMeshBuffers</c> streams it
	/// (<c>CResourceStream</c>: each array aligned to its element, offsets relative to where they're stored, empty arrays
	/// at offset 0): the header, the vertex then index buffers' descriptions, then each one's layout fields and bytes.
	/// </summary>
	internal static int RegisterMeshBuffers( ResourceWriter resource, MeshBuffers mesh )
	{
		// Keep the same handles for sizing and writing, even if the mesh replaces a buffer.
		var primary = mesh.Vertices;
		var ib = mesh.Indices;
		int vbCount = primary.IsValid ? 1 + (mesh.AdditionalStreams?.Count ?? 0) : 0;
		int ibCount = ib.IsValid ? 1 : 0;

		const int vbArray = 16;
		int ibArray = checked(vbArray + vbCount * BufferDataSize);
		int size = checked(ibArray + ibCount * BufferDataSize);
		var streams = new (VertexBufferHandle Buffer, int Fields, int Data)[vbCount];
		for ( int i = 0; i < vbCount; i++ )
		{
			var vb = i == 0 ? primary : mesh.AdditionalStreams[i - 1];
			int fields = Align4( size );
			int data = checked(fields + vb.Fields.Length * LayoutFieldSize);
			streams[i] = (vb, fields, data);
			size = checked(data + vb.Data.Length);
		}

		int ibData = ib.IsValid ? Align4( size ) : 0;
		if ( ib.IsValid )
			size = checked(ibData + ib.Data.Length);

		return resource.RegisterAdditionalBlock( RESOURCE_BLOCK_ID_MBUF, size, Write );

		static int Align4( int at ) => checked(at + 3) & ~3;

		static void Array( Span<byte> block, int at, int target, int count )
		{
			WriteInt32LittleEndian( block[at..], count > 0 ? target - at : 0 );
			WriteInt32LittleEndian( block[(at + 4)..], count );
		}

		static void Buffer( Span<byte> block, int at, int count, int size, int fieldsAt, int fieldCount, int dataAt, NativeBytes data )
		{
			WriteInt32LittleEndian( block[at..], count );
			WriteInt32LittleEndian( block[(at + 4)..], size );
			Array( block, at + 8, fieldsAt, fieldCount );
			Array( block, at + 16, dataAt, data.Length );
			data.Span.CopyTo( block[dataAt..] );
			GC.KeepAlive( data );
		}

		void Write( Span<byte> span )
		{
			Array( span, 0, vbArray, vbCount );
			Array( span, 8, ibArray, ibCount );

			for ( int i = 0; i < streams.Length; i++ )
			{
				var (vb, fields, data) = streams[i];
				Buffer( span, vbArray + i * BufferDataSize, vb.ElementCount, vb.ElementSize, fields, vb.Fields.Length, data, vb.Data );
				for ( int f = 0; f < vb.Fields.Length; f++ )
				{
					var field = vb.Fields[f];
					var to = span.Slice( fields + f * LayoutFieldSize, LayoutFieldSize );
					var name = field.Semantic.AsSpan();
					System.Text.Encoding.ASCII.GetBytes( name[..Math.Min( name.Length, SemanticNameSize - 1 )], to );
					WriteInt32LittleEndian( to[32..], field.SemanticIndex );
					WriteUInt32LittleEndian( to[36..], (uint)field.Format );
					WriteInt32LittleEndian( to[40..], field.Offset );
					WriteInt32LittleEndian( to[44..], field.Slot );
					WriteInt32LittleEndian( to[48..], field.PerInstance ? 1 : 0 );
					WriteInt32LittleEndian( to[52..], field.InstanceStepRate );
				}
			}

			if ( ib.IsValid )
				Buffer( span, ibArray, ib.ElementCount, sizeof( int ), 0, 0, ibData, ib.Data );
		}
	}

	unsafe int WriteMDATBlock( int meshIndex )
	{
		var bytes = MeshGlue.SerializeMeshData( _native, meshIndex );
		if ( bytes is not { Length: > 0 } ) return -1;
		var buffers = _meshes?[meshIndex];
		var streams = buffers?.AdditionalStreams;
		if ( streams is { Count: > 0 } || buffers?.BonePalette is not null || buffers?.BoneWeightCount is not (null or 4) )
		{
			// Native serializes the primary binding. The other streams live with the mesh buffers.
			KeyValues3 metadata;
			fixed ( byte* p = bytes ) metadata = ResourceReaderGlue.LoadKV3( (IntPtr)p, bytes.Length );
			try
			{
				var skeleton = metadata.FindMember( "m_skeleton" );
				if ( !skeleton.IsNull )
				{
					if ( buffers.BoneWeightCount is int count ) skeleton.SetMemberInt( "m_nBoneWeightCount", count );
					if ( buffers.BonePalette is { } palette ) SelectMeshBones( skeleton.FindMember( "m_bones" ), palette );
				}
				var objects = metadata.FindMember( "m_sceneObjects" );
				var starts = buffers.DrawStreamStarts;
				var index = 0;
				for ( int o = 0; streams is not null && o < objects.GetArrayLength(); ++o )
				{
					var draws = objects.GetArrayElement( o ).FindMember( "m_drawCalls" );
					for ( int d = 0; d < draws.GetArrayLength(); ++d, ++index )
					{
						var draw = draws.GetArrayElement( d );
						var bindings = draw.FindMember( "m_vertexBuffers" );

						// The base vertex moves every stream, so a draw's own start is bound relative to it
						var start = starts is null ? 0 : starts[index] - draw.FindMember( "m_nBaseVertex" ).GetValueInt();
						for ( int i = 0; i < streams.Count; ++i )
						{
							var binding = bindings.ArrayAddToTail();
							binding.SetToEmptyTable();
							binding.SetMemberInt( "m_hBuffer", i + 1 );
							binding.SetMemberInt( "m_nBindOffsetBytes", start * streams[i].ElementSize );
						}
					}
				}
				bytes = metadata.Save();
			}
			finally
			{
				metadata.DeleteThis();
			}
		}
		return _resource.RegisterAdditionalBlock( RESOURCE_BLOCK_ID_MDAT, bytes );
	}

	static void SelectMeshBones( KeyValues3 bones, int[] palette )
	{
		var selected = KeyValues3.Create();
		try
		{
			selected.SetToEmptyArray();
			var count = bones.GetArrayLength();
			foreach ( var index in palette )
			{
				if ( index >= count || count == 0 )
					throw new System.IO.InvalidDataException( "Mesh palette references a missing model bone" );
				selected.ArrayAddToTail().CopyFrom( bones.GetArrayElement( Math.Max( index, 0 ) ) );
			}
			bones.CopyFrom( selected );
		}
		finally
		{
			selected.DeleteThis();
		}
	}

	unsafe void WriteDATABlock()
	{
		var bytes = MeshGlue.SerializeModelData( _native );
		if ( bytes is not { Length: > 0 } ) return;
		if ( _meshes is { } meshes && meshes.Any( m => m.BonePalette is not null ) )
		{
			KeyValues3 data;
			fixed ( byte* p = bytes ) data = ResourceReaderGlue.LoadKV3( (IntPtr)p, bytes.Length );
			try
			{
				var starts = data.FindMember( "m_remappingTableStarts" );
				var table = data.FindMember( "m_remappingTable" );
				// Native builder meshes use model-wide indices. Imported streams address a mesh-local palette.
				var remapped = new List<int>();
				for ( int i = 0; i < meshes.Length; i++ )
				{
					var start = starts.GetArrayElement( i );
					var oldStart = start.GetValueInt();
					var oldEnd = i + 1 < meshes.Length ? starts.GetArrayElement( i + 1 ).GetValueInt() : table.GetArrayLength();
					start.SetValueInt( remapped.Count );
					if ( meshes[i].BonePalette is { } palette )
						remapped.AddRange( palette );
					else
						for ( int j = oldStart; j < oldEnd; j++ )
							remapped.Add( table.GetArrayElement( j ).GetValueInt() );
				}
				table.SetToEmptyArray();
				foreach ( var index in remapped )
					table.ArrayAddToTail().SetValueInt( index );
				bytes = data.Save();
			}
			finally
			{
				data.DeleteThis();
			}
		}
		_resource.SetDataBlock( bytes );
	}

	int WritePHYSBlock()
	{
		var bytes = MeshGlue.SerializePhysicsData( _native );
		if ( bytes is not { Length: > 0 } ) return -1;
		return _resource.RegisterAdditionalBlock( RESOURCE_BLOCK_ID_PHYS, bytes );
	}
}
