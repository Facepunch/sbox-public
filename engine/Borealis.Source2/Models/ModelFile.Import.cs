using Borealis.Source2.Resources;
using System.Linq;
using System.Numerics;

namespace Borealis.Source2.Models;

public sealed partial class ModelFile
{
	/// <summary>Collect builder inputs only while importing a VMDL. Rendering keeps its usual merged vertex streams.</summary>
	internal sealed class ImportData( Action<Dictionary<string, object>> readPhysics )
	{
		internal (Vector3 Mins, Vector3 Maxs) HullBounds { get; private set; }
		internal (Vector3 Mins, Vector3 Maxs) ViewBounds { get; private set; }

		internal ModelFile Read( byte[] data, Func<string, byte[]> external )
			=> ModelFile.Read( data, external, null, 0, import: this );

		internal void ReadBounds( Dictionary<string, object> info, Vector3 mins, Vector3 maxs )
		{
			(Vector3, Vector3) Bounds( string minKey, string maxKey ) =>
				info?.Get( minKey ) is object[] min && info.Get( maxKey ) is object[] max
					? (Kv.Vector3( min ), Kv.Vector3( max )) : (mins, maxs);

			HullBounds = Bounds( "m_vHullMin", "m_vHullMax" );
			ViewBounds = Bounds( "m_vViewMin", "m_vViewMax" );
		}

		internal void ReadPhysics( ResourceFile resource, IReadOnlyList<(string Type, int Offset, int Size)> blocks, Dictionary<string, object> root,
			Dictionary<string, object> control, string name, Func<string, byte[]> external )
		{
			if ( control?.Get( "embedded_physics" ) is Dictionary<string, object> physics )
			{
				var block = Block( resource, blocks, physics.Get( "phys_data_block" ), "PHYS", name );
				readPhysics( resource.Has( "NTRO" ) && !Kv3.IsBinaryKv3( block )
					? new IntrospectionReader( resource, "PHYS", "VPhysXAggregateData_t" ).Read()
					: ResourceFile.ReadObject( block ) );
			}
			else if ( root.Get( "m_refPhysicsData" ) is object[] referencesToPhysics )
			{
				foreach ( var path in referencesToPhysics.OfType<string>() )
					if ( external?.Invoke( path ) is { } bytes )
						readPhysics( ResourceFile.Read( bytes ).ReadData() );
			}
		}

		internal static MorphSet ReadExternalMorphs( Dictionary<string, object> mesh, Func<string, byte[]> external )
		{
			if ( mesh.Get( "m_morphSet" ) is not string { Length: > 0 } path || external?.Invoke( path ) is not { } bytes )
				return null;

			var resource = ResourceFile.Read( bytes );
			if ( !resource.Has( "MRPH" ) ) return MorphSet.Read( resource.ReadData() );
			var block = resource.Block( "MRPH" );
			return resource.Has( "NTRO" ) && !Kv3.IsBinaryKv3( block )
				? MorphSet.Read( new IntrospectionReader( resource, "MRPH", "MorphSetData_t" ).Read() )
				: MorphSet.Read( block );
		}

		internal List<Dictionary<string, object>> Attachments { get; } = [];
		internal List<Dictionary<string, object>> HitboxSets { get; } = [];

		internal void ReadMeshMetadata( Dictionary<string, object> root )
		{
			HitboxSets.AddRange( Kv.Objects( root.Get( "m_hitboxsets" ) ) );
			Attachments.AddRange( Kv.Objects( root.Get( "m_attachments" ) ) );
		}
	}
}
