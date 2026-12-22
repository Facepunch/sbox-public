using Borealis.Source2.Materials;
using Borealis.Source2.Models;
using System.IO;
using System.Text.Json.Nodes;
using ColorFormat = Borealis.Source2.Models.ColorFormat;

namespace Sandbox;

internal static partial class VmdlImporter
{
	// Decode the resource and its dependencies on a worker. Native meshes, surfaces and
	// materials are only touched when the caller publishes the model on the main thread.
	internal static IEnumerable<Model> Prepare( string name, byte[] bytes, Func<string, byte[]> readResource, Func<string, Material> resolveMaterial, Func<uint, Surface> resolveSurface = null, Action<JsonObject> resolveData = null )
	{
		ArgumentNullException.ThrowIfNull( resolveMaterial );
		var bodies = new List<Dictionary<string, object>>();
		var import = new ModelFile.ImportData( bodies.Add );
		var file = import.Read( bytes, readResource );
		var morphAtlases = new Dictionary<string, TextureFile>( StringComparer.OrdinalIgnoreCase );
		var draws = new List<(string Material, Action<ModelBuilder, Material> Add)>();
		for ( int i = 0; i < file.Meshes.Count; i++ )
		{
			var source = file.Meshes[i];
			var bones = file.MeshBoneToModelBone( i );
			var atlas = ReadMorphAtlas( source, readResource, morphAtlases );
			int vertexId = 0;
			foreach ( var draw in source.DrawCalls )
			{
				int firstVertexId = vertexId;
				vertexId = checked(vertexId + draw.VertexCount);
				if ( draw.IndexCount == 0 || draw.VertexBuffers.Count == 0 ) continue;
				draws.Add( (draw.Material, PrepareDraw( source, draw, bones, atlas, firstVertexId )) );
			}
		}

		return CreateSteps( name, file, import, bodies, draws, resolveMaterial, resolveSurface, resolveData );
	}

	// Null marks a safe pause between native operations. The last step returns the complete model.
	static IEnumerable<Model> CreateSteps( string name, ModelFile file, ModelFile.ImportData import,
		List<Dictionary<string, object>> bodies, List<(string Material, Action<ModelBuilder, Material> Add)> draws,
		Func<string, Material> resolveMaterial, Func<uint, Surface> resolveSurface, Action<JsonObject> resolveData )
	{
		ThreadSafe.AssertIsMainThread();
		var builder = Model.Builder.WithName( name );
		int bodyCount = 0, surfaceOffset = 0;
		Dictionary<int, Vector3> massCenters = null;
		Dictionary<string, string> clothParents = null;
		foreach ( var body in bodies )
		{
			bodyCount += AddPhysics( builder, body, bodyCount, ref massCenters, resolveSurface, ref surfaceOffset );
			ReadClothParents( body, ref clothParents );
			yield return null;
		}
		Material fallback = null;
		Material DefaultSurface() => fallback ??= Material.Load( "materials/dev/primary_white.vmat" );

		var skins = new Material[file.MaterialGroups.Count][];
		for ( int i = 0; i < skins.Length; i++ )
		{
			var paths = file.MaterialGroups[i].Materials;
			skins[i] = new Material[paths.Count];
			for ( int j = 0; j < paths.Count; j++ )
			{
				skins[i][j] = resolveMaterial( paths[j] );
				yield return null;
			}
		}
		var defaults = new Dictionary<string, Material>( StringComparer.OrdinalIgnoreCase );
		if ( skins.Length > 0 )
		{
			for ( int slot = 0; slot < skins[0].Length; slot++ )
			{
				// Some default materials are absent from the game. Use a shipped skin for the same slot.
				skins[0][slot] ??= skins.Select( skin => skin.ElementAtOrDefault( slot ) ).FirstOrDefault( m => m is not null );
				var path = file.MaterialGroups[0].Materials[slot];
				if ( !string.IsNullOrEmpty( path ) ) defaults.TryAdd( path, skins[0][slot] );
			}
		}

		builder.WithHullBounds( new BBox( import.HullBounds.Mins, import.HullBounds.Maxs ) );
		builder.WithViewBounds( new BBox( import.ViewBounds.Mins, import.ViewBounds.Maxs ) );
		for ( int lod = 0; lod < Math.Min( 8, file.LodSwitchDistances.Count ); lod++ )
			builder.WithLodDistance( lod, file.LodSwitchDistances[lod] );

		var skeleton = file.Skeleton;
		var bindPose = skeleton.BindPose();
		for ( int i = 0; i < skeleton.Count; i++ )
		{
			var parent = skeleton.Parents[i];
			var parentName = parent < 0 ? null : skeleton.Names[parent];
			if ( parentName is null && clothParents?.TryGetValue( skeleton.Names[i], out var driver ) == true
				&& skeleton.Names.Take( i ).Contains( driver, StringComparer.OrdinalIgnoreCase ) )
				parentName = driver;
			var radius = i < skeleton.Spheres.Count ? skeleton.Spheres[i] : 0;
			builder.AddBone( skeleton.Names[i], bindPose[i].Translation, System.Numerics.Quaternion.CreateFromRotationMatrix( bindPose[i] ), new BBox( -Vector3.One * radius, Vector3.One * radius ),
				parentName );
		}

		var hitboxProperties = AddHitboxes( builder, import.HitboxSets, resolveSurface );

		yield return null;
		foreach ( var (path, add) in draws )
		{
			var material = string.IsNullOrEmpty( path ) ? null : (defaults.TryGetValue( path, out var skin ) ? skin : resolveMaterial( path )) ?? DefaultSurface();
			add( builder, material );
			yield return null;
		}

		for ( int i = 0; i < skins.Length; i++ )
		{
			var variant = builder.AddMaterialGroup( file.MaterialGroups[i].Name );
			for ( int slot = 0; slot < skins[i].Length; slot++ )
				variant.AddMaterial( skins[i][slot] ?? skins[0].ElementAtOrDefault( slot ) ?? DefaultSurface() );
		}

		var model = builder.CreateInternal( native =>
		{
			if ( file.KeyValues.Length > 0 ) WriteModelKeys( native, file.KeyValues, resolveData );
			AddAttachments( native, import.Attachments );
			if ( file.MeshGroups.Count == 0 ) return;

			foreach ( var group in file.MeshGroups )
				native.AddMeshGroup( group );
			native.SetDefaultMeshGroupMask( file.DefaultMeshGroupMask );
		} );
		if ( model is null ) yield break;

		// The runtime body descriptor has no mass-center fields. Keep overrides on the model physics parts.
		if ( massCenters is not null && model.Physics is { } physics )
		{
			foreach ( var (index, center) in massCenters )
			{
				physics.Parts[index].OverrideMassCenter = true;
				physics.Parts[index].MassCenterOverride = center;
			}
		}

		if ( file.MeshGroups.Count > 0 )
		{
			model.SetBodyParts( file.BodyGroups.Select( ( group, i ) => new Model.BodyPart
			{
				Index = i,
				Name = group.Name,
				Mask = group.Mask,
				Choices = group.Choices.Select( ( mask, c ) => new Model.BodyPart.Choice( group.ChoiceNames[c], mask ) ).ToArray()
			} ).ToList() );
		}

		ApplyHitboxProperties( model, hitboxProperties );
		foreach ( var mesh in file.Meshes )
		{
			if ( mesh.Morphs is not { } morphs ) continue;
			foreach ( var controller in morphs.Controllers )
				model.Morphs.AddControllerRange( controller.Name, controller.Min );
		}
		yield return model;
	}

	static Action<ModelBuilder, Material> PrepareDraw( ModelMesh source, MeshDrawCall draw, int[] bones, TextureFile atlas, int firstVertexId )
	{
		var primitive = draw.Primitive switch
		{
			PrimitiveKind.Triangles => MeshPrimitiveType.Triangles,
			PrimitiveKind.TriangleStrip => MeshPrimitiveType.TriangleStrip,
			PrimitiveKind.Lines => MeshPrimitiveType.Lines,
			PrimitiveKind.LineStrip => MeshPrimitiveType.LineStrip,
			PrimitiveKind.Points => MeshPrimitiveType.Points,
			_ => throw new InvalidDataException( $"Unsupported mesh primitive {draw.Primitive}" )
		};
		var buffer = source.IndexBuffers[draw.IndexBuffer.Buffer];
		int first = checked(draw.StartIndex + draw.IndexBuffer.Offset / buffer.Size);
		if ( first < 0 || draw.IndexCount < 0 || draw.IndexCount > buffer.Count - first )
			throw new InvalidDataException( "Draw exceeds its index buffer" );
		var indices = new int[draw.IndexCount];
		int maxIndex = -1;
		for ( int i = 0; i < indices.Length; i++ )
		{
			indices[i] = checked((int)buffer[first + i]);
			maxIndex = Math.Max( maxIndex, indices[i] );
		}

		if ( atlas is not null && maxIndex >= draw.VertexCount )
			throw new InvalidDataException( "Morph draw index outside its vertex range" );
		var morphs = atlas is null ? null : MorphRows( source, atlas, firstVertexId, draw.VertexCount );

		// Morph texels address vertices across draws. Keep the columns of a partial first row.
		int padding = morphs is null ? 0 : firstVertexId % source.Morphs.Width;
		int count = draw.VertexCount;
		List<int> sparse = null;
		if ( morphs is null && (maxIndex != count - 1 || count > indices.Length) )
		{
			// Some draws address a subset of a shared buffer with non-local indices.
			sparse = CompactIndices( indices );
			count = sparse.Count;
		}
		if ( padding != 0 )
			for ( int i = 0; i < indices.Length; i++ ) indices[i] = checked(indices[i] + padding);

		var streams = new List<(MeshVertexBuffer Buffer, ReadOnlyMemory<byte> Data)>();
		Vector3[] vertices = null;
		bool trace = (source.LodMask & 1) != 0 && primitive == MeshPrimitiveType.Triangles;
		foreach ( var binding in draw.VertexBuffers )
		{
			var vb = source.VertexBuffers[binding.Buffer];
			var data = vb.Data.AsMemory( binding.Offset );
			if ( vb.Fields.Any( f => f.PerInstance ) )
			{
				streams.Add( (vb, data[..(data.Length / vb.Stride * vb.Stride)]) );
				continue;
			}

			var rows = DrawVertices( data, vb.Stride, draw.BaseVertex, count, padding, sparse );
			if ( source.BoneWeightCount > 4 && vb.Find( "BLENDINDICES" ) is not null )
			{
				vb = ReduceBoneWeights( vb, rows.Span );
				rows = vb.Data;
			}
			streams.Add( (vb, rows) );
			if ( trace && vb.Find( "POSITION" ) is { } position )
			{
				vertices = new Vector3[count + padding];
				for ( int i = 0; i < vertices.Length; i++ )
				{
					var v = position.Read( rows.Span.Slice( i * vb.Stride, vb.Stride )[position.Offset..] );
					vertices[i] = new Vector3( v.X, v.Y, v.Z );
				}
				trace = false;
			}
		}
		return ( builder, material ) =>
		{
			var mesh = new Mesh( source.Name, material, primitive ) { Bounds = new BBox( source.Mins, source.Maxs ) };
			if ( bones.Length > 0 )
			{
				mesh.Buffers.BoneWeightCount = Math.Min( source.BoneWeightCount, 4 );
				mesh.Buffers.BonePalette = bones;
			}
			mesh.Buffers.CompiledMorphs = morphs;
			foreach ( var (vb, data) in streams )
				mesh.AddVertexStream( vb.Fields, vb.Stride, data.Span );
			if ( vertices is not null )
				builder.AddTraceMesh( vertices.AsSpan(), indices.AsSpan() );
			mesh.CreateIndexBuffer( indices.Length, indices );
			builder.AddMesh( mesh, source.LodMask, source.MeshGroupMask );
		};
	}

	// Source 2 packs eight byte weights into one ushort4 and eight indices into a ushort4 or uint4.
	// The vertex cache consumes four influences. Keep the strongest pairs and make their bytes sum to 255.
	internal static MeshVertexBuffer ReduceBoneWeights( MeshVertexBuffer source, ReadOnlySpan<byte> rows )
	{
		if ( source.Find( "BLENDINDICES" ) is not { } indices || source.Find( "BLENDWEIGHT" ) is not { Format: ColorFormat.R16G16B16A16_UNORM } weights )
			throw new InvalidDataException( "Missing packed skinning fields" );

		var indexSize = indices.Format switch
		{
			ColorFormat.R16G16B16A16_UINT or ColorFormat.R16G16B16A16_SINT => 1,
			ColorFormat.R32G32B32A32_UINT or ColorFormat.R32G32B32A32_SINT => 2,
			_ => throw new InvalidDataException( $"Unsupported packed bone indices {indices.Format}" )
		};

		var fields = source.Fields.ToArray();
		fields[Array.IndexOf( fields, indices )] = indices with { Format = indexSize == 1 ? ColorFormat.R8G8B8A8_UINT : ColorFormat.R16G16B16A16_UINT };
		fields[Array.IndexOf( fields, weights )] = weights with { Format = ColorFormat.R8G8B8A8_UNORM };

		var data = rows.ToArray();
		Span<int> best = stackalloc int[4];
		for ( int offset = 0; offset < rows.Length; offset += source.Stride )
		{
			var vertex = rows.Slice( offset, source.Stride );
			var input = vertex.Slice( weights.Offset, 8 );
			for ( int i = 0; i < 8; i++ )
			{
				int j = Math.Min( i, 4 );
				while ( j > 0 && input[i] > input[best[j - 1]] )
				{
					if ( j < 4 ) best[j] = best[j - 1];
					j--;
				}
				if ( j < 4 ) best[j] = i;
			}

			var output = data.AsSpan( offset, source.Stride );
			int total = Math.Max( 1, input[best[0]] + input[best[1]] + input[best[2]] + input[best[3]] );
			int remaining = 255;
			for ( int i = 3; i >= 0; i-- )
			{
				vertex.Slice( indices.Offset + best[i] * indexSize, indexSize ).CopyTo( output[(indices.Offset + i * indexSize)..] );
				int weight = i == 0 ? remaining : (input[best[i]] * 255 + total / 2) / total;
				output[weights.Offset + i] = (byte)weight;
				remaining -= weight;
			}
		}

		return new MeshVertexBuffer( data.Length / source.Stride, source.Stride, fields, data );
	}

	internal static ReadOnlyMemory<byte> DrawVertices( ReadOnlyMemory<byte> data, int stride, int first, int count, int padding, List<int> sparse )
	{
		if ( sparse is not null )
		{
			var rows = new byte[checked(count * stride)];
			for ( int i = 0; i < count; i++ )
				data.Span.Slice( checked((first + sparse[i]) * stride), stride ).CopyTo( rows.AsSpan( i * stride ) );
			return rows;
		}

		var vertices = data.Slice( checked(first * stride), checked(count * stride) );
		if ( padding == 0 ) return vertices;

		var padded = new byte[checked((count + padding) * stride)];
		for ( int i = 0; i < padding; i++ )
			vertices.Span[..stride].CopyTo( padded.AsSpan( i * stride ) );
		vertices.Span.CopyTo( padded.AsSpan( padding * stride ) );
		return padded;
	}

	internal static List<int> CompactIndices( int[] indices )
	{
		var local = new Dictionary<int, int>();
		var vertices = new List<int>();
		for ( int i = 0; i < indices.Length; i++ )
		{
			var index = indices[i];
			if ( !local.TryGetValue( index, out var mapped ) )
			{
				mapped = vertices.Count;
				local.Add( index, mapped );
				vertices.Add( index );
			}
			indices[i] = mapped;
		}
		return vertices;
	}

	static void WriteModelKeys( NativeEngine.ModelBuilder builder, string text, Action<JsonObject> resolveData )
	{
		var header = text.IndexOf( "-->", StringComparison.Ordinal );
		var version4 = header >= 0 && text.AsSpan( 0, header ).Contains( "format:vmdlkeys4:", StringComparison.Ordinal );
		if ( !version4 && resolveData is null )
		{
			builder.SetModelKeyValueText( text );
			return;
		}

		KeyValues3 data;
		if ( version4 )
		{
			// The native reader supports up to v3. Normalize newer resource flags for the generic reader.
			var body = text.AsSpan( header + 3 ).TrimStart().ToString();
			data = NativeEngine.EngineGlue.LoadKeyValues3( body.Replace( "resource_name:\"", "resource:\"" ).Replace( "soundevent:\"", "\"" ) );
		}
		else
		{
			// Keep the format header so the same conversions run as for a native model.
			data = NativeEngine.ModelBuilder.ReadModelKeyValues( text );
		}

		if ( data.IsNull ) return;
		try
		{
			if ( !data.IsTable() ) return;
			if ( version4 ) FilterConstraints( data.FindMember( "BoneConstraintList" ) );
			if ( resolveData is not null ) ResolveGameData( data, resolveData );
			if ( !builder.SetModelKeyValues( data ) )
				throw new InvalidDataException( "Could not serialize model game data." );
		}
		finally
		{
			data.DeleteThis();
		}
	}

	// Only copy edited nodes back. JSON cannot represent all of the native
	// types in animation and constraint data.
	static void ResolveGameData( KeyValues3 keys, Action<JsonObject> resolve )
	{
		if ( NativeEngine.EngineGlue.KeyValues3ToJson( keys ) is not { } json || JsonNode.Parse( json ) is not JsonObject original ) return;
		var data = original.DeepClone().AsObject();
		resolve( data );

		foreach ( var (name, node) in data )
		{
			if ( node is null || JsonNode.DeepEquals( node, original[name] ) ) continue;
			var value = NativeEngine.EngineGlue.JsonToKeyValues3( node.ToJsonString() );
			if ( value.IsNull ) throw new InvalidDataException( $"Invalid model game data for {name}." );
			try
			{
				keys.FindOrCreateMember( name ).CopyFrom( value );
			}
			finally
			{
				value.DeleteThis();
			}
		}
	}

	static void FilterConstraints( KeyValues3 list )
	{
		if ( list.IsNull || !list.IsArray() ) return;
		for ( int i = list.GetArrayLength() - 1; i >= 0; i-- )
		{
			var item = list.GetArrayElement( i );
			if ( item.GetMemberString( "_class" ) is "CPointConstraint" or "COrientConstraint" or "CQuaternionConstraint"
				or "CAimConstraint" or "CTwistConstraint" or "CTiltTwistConstraint" or "CMorphConstraint"
				or "CParentConstraint" or "CBoneConstraintPoseSpaceMorph" or "CBoneConstraintPoseSpaceBone" )
				continue;
			list.ArrayRemoveMultiple( i, 1 );
		}
	}

	static void AddAttachments( NativeEngine.ModelBuilder builder, List<Dictionary<string, object>> attachments )
	{
		if ( attachments.Count == 0 ) return;
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var entry in attachments )
		{
			if ( entry.GetValueOrDefault( "value" ) is not Dictionary<string, object> value ||
				value.GetValueOrDefault( "m_name" ) is not string name || !seen.Add( name ) ) continue;

			var count = (int)Kv.Number( value.GetValueOrDefault( "m_nInfluences" ) );
			if ( count is < 1 or > 3 ||
				value.GetValueOrDefault( "m_influenceNames" ) is not object[] names || names.Length < count ||
				value.GetValueOrDefault( "m_vInfluenceOffsets" ) is not object[] offsets || offsets.Length < count ||
				value.GetValueOrDefault( "m_vInfluenceRotations" ) is not object[] rotations || rotations.Length < count ) continue;

			var weights = value.GetValueOrDefault( "m_influenceWeights" ) as object[];
			var roots = value.GetValueOrDefault( "m_bInfluenceRootTransform" ) as object[];
			var flags = value.GetValueOrDefault( "m_influenceFlags" ) as object[];
			var ignoreRotation = value.GetValueOrDefault( "m_bIgnoreRotation" ) is true;
			for ( int i = 0; i < count; i++ )
			{
				var root = flags?.ElementAtOrDefault( i ) is string flag
					? !flag.Equals( "ATTACHMENT_INFLUENCE_FLAGS_NONE", StringComparison.OrdinalIgnoreCase )
					: roots?.ElementAtOrDefault( i ) is true;
				var bone = root ? "" : names[i] as string;
				// The native model resolves missing bones and renormalizes the remaining weights.
				if ( bone is null ) continue;
				var weight = (float)Kv.Number( weights?.ElementAtOrDefault( i ), 1 );
				builder.AddRunTimeAttachment( name, bone, Kv.Vector3( offsets[i] ), Kv.Quaternion( rotations[i] ), weight, ignoreRotation );
			}
		}
	}
}
