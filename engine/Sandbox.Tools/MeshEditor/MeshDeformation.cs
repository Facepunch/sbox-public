using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;

namespace Editor.MeshEditor;

public static class MeshDeformationExtensions
{
	// A replacement or undo supplies a new payload. Cache only its settings, never the expanded rest pose.
	static readonly ConditionalWeakTable<JsonObject, MeshDeformation> Stacks = new();

	extension( MeshComponent component )
	{
		public MeshDeformation Deformation => component.MeshEditorData.Value is { } data ? Stacks.GetValue( data, Read ) : null;

		public void PreviewMesh( PolygonMesh mesh ) => component.SetEditorPreview( mesh );

		public void ClearDeformation() => component.MeshEditorData.Value = null;

		public void SetDeformation( MeshDeformer[] layers, bool enabled, Vector3[] source ) =>
			component.SaveDeformation( layers, enabled, source, null );

		public void SetDeformation( MeshDeformer[] layers, bool enabled, DeformationSurface surface ) =>
			component.SaveDeformation( layers, enabled, surface.Source.AsSpan( 0, surface.VertexCount ), surface );

		void SaveDeformation( MeshDeformer[] layers, bool enabled, ReadOnlySpan<Vector3> source, DeformationSurface surface )
		{
			var data = new MeshDeformation { Layers = layers, Enabled = enabled };
			var json = JsonSerializer.SerializeToNode( data, Json.options ).AsObject();
			var previous = component.MeshEditorData.Value;
			json["Source"] = previous?["Source"]?.DeepClone() ?? Compress( source );
			if ( (previous?["Subdivision"]?.DeepClone() ?? surface?.Save()) is { } subdivision )
				json["Subdivision"] = subdivision;
			component.MeshEditorData.Value = json;
			Stacks.Add( json, data );
		}

		public Vector3[] ReadDeformationSource()
		{
			if ( component.MeshEditorData.Value is not { } data ) return component.Mesh.GetVertexPositions().ToArray();
			if ( data["Source"] is not JsonValue source || !source.TryGetValue<string>( out var encoded ) ) return null;
			return Decompress( encoded, component.Mesh.VertexHandles.Count() );
		}
	}

	internal static Vector3[] Decompress( string encoded, int count )
	{
		try
		{
			using var stream = new MemoryStream( Convert.FromBase64String( encoded ) );
			using var gzip = new GZipStream( stream, CompressionMode.Decompress );
			var positions = new Vector3[count];
			gzip.ReadExactly( MemoryMarshal.AsBytes( positions.AsSpan() ) );
			return gzip.ReadByte() == -1 ? positions : null;
		}
		catch ( Exception e ) when ( e is InvalidDataException or EndOfStreamException or FormatException )
		{
			Log.Warning( $"Unable to read deformer positions. {e.Message}" );
			return null;
		}
	}

	internal static string Compress( ReadOnlySpan<Vector3> positions )
	{
		using var stream = new MemoryStream();
		using ( var gzip = new GZipStream( stream, CompressionLevel.Fastest, leaveOpen: true ) )
			gzip.Write( MemoryMarshal.AsBytes( positions ) );
		return Convert.ToBase64String( stream.GetBuffer(), 0, (int)stream.Length );
	}

	static MeshDeformation Read( JsonObject data )
	{
		try
		{
			return new MeshDeformation
			{
				Layers = data["Layers"]?.Deserialize<MeshDeformer[]>( Json.options ),
				Enabled = data["Enabled"]?.Deserialize<bool>( Json.options ) ?? true
			};
		}
		catch ( Exception e ) when ( e is JsonException or NotSupportedException )
		{
			Log.Warning( $"Unable to edit the mesh deformation stack. Keeping the saved geometry. {e.Message}" );
			return new();
		}
	}
}

/// <summary>The component stores the evaluated mesh. Only the editor reads the layer stack.</summary>
public sealed class MeshDeformation
{
	public MeshDeformer[] Layers { get; init; }
	public bool Enabled { get; init; } = true;
}

/// <summary>
/// Register each deformer here with a stable file identifier. The editor uses the same
/// list for its buttons. Mark editable settings with [Property] and implement Map in
/// volume space, with length along X. Replace arrays on edit so snapshots can share them.
/// </summary>
[JsonDerivedType( typeof( BendDeformer ), "bend" )]
[JsonDerivedType( typeof( LatticeDeformer ), "lattice" )]
[JsonDerivedType( typeof( PathDeformer ), "path" )]
[JsonDerivedType( typeof( NoiseDeformer ), "noise" )]
public abstract record MeshDeformer
{
	public static IEnumerable<Type> Types => typeof( MeshDeformer ).GetCustomAttributes<JsonDerivedTypeAttribute>().Select( a => a.DerivedType );

	public Transform MeshToVolume { get; set; }
	public Vector3 Size { get; set; }
	public bool Disabled { get; set; }

	/// <summary>Initialize or resize any controls when fitting a new volume.</summary>
	public virtual void Fit( Vector3 size ) => Size = size;

	/// <summary>Return a mapping for this edit, or null for invalid settings. Keep derived data out of the saved layer.</summary>
	public virtual MeshDeformer Prepare() => this;

	public abstract Vector3 Map( Vector3 point );

	public bool Apply( Span<Vector3> vertices, Transform space )
	{
		if ( Disabled ) return true;

		foreach ( ref var vertex in vertices )
		{
			var p = space.PointToWorld( vertex );
			var result = Map( p );
			if ( result == p ) continue;
			vertex = space.PointToLocal( result );
			if ( !vertex.IsFinite ) return false;
		}

		return true;
	}
}
