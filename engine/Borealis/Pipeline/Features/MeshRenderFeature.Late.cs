using System.Runtime.InteropServices;

namespace Borealis.Features;

/// <summary>
/// Native draws static opaque meshes before dynamic custom objects. This keeps depth-free additive draws, such as
/// sprites, visible over the meshes behind them.
/// </summary>
internal sealed partial class MeshRenderFeature
{
	/// <summary>
	/// Move the opaque list's custom objects into <see cref="RunLists.LateCustom"/>, keeping their order.
	/// </summary>
	static void TakeCustom( RunLists layers )
	{
		var runs = CollectionsMarshal.AsSpan( layers.Opaque );
		var items = layers.ItemsByBit[0];
		var kept = 0;
		for ( int i = 0; i < items.Count; i++ )
		{
			var item = items[i];
			if ( runs[item.Run].Custom is not null )
			{
				layers.LateCustom.Add( item );
				continue;
			}

			items[kept++] = item;
		}

		CollectionsMarshal.SetCount( items, kept );
	}

	/// <summary>Late custom draws belong to layers that include the opaque list.</summary>
	internal int LateCustomCount( ViewPass view, MeshLayer layer ) => (layer.Runs & MeshRuns.Opaque) != 0 ? view.State<RunLists>( this ).LateCustom.Count : 0;

	internal void DrawLateCustom( GpuContext context, ViewPass view, MeshLayer layer, int first, int count, ref RenderStats stats )
	{
		var lists = view.State<RunLists>( this );
		var items = CollectionsMarshal.AsSpan( lists.LateCustom );
		DrawItems( context, view, CollectionsMarshal.AsSpan( lists.Opaque ), items.Slice( first, Math.Min( count, items.Length - first ) ), layer, ref stats, MeshRuns.Opaque );
	}
}

/// <summary>
/// Records the mesh feature's late opaque custom draws on the main thread, after preceding features.
/// </summary>
internal sealed class LateCustomFeature( MeshRenderFeature meshes ) : RenderFeature
{
	public override Type ObjectType => typeof( CustomObject );

	internal override bool Accepts( Type type ) => false;

	internal override int RunCount( ViewPass view, MeshLayer layer ) => meshes.LateCustomCount( view, layer );

	internal override bool CanRecordOffMainThread( ViewPass view, MeshLayer layer ) => !layer.DrawsCustomObjects || meshes.LateCustomCount( view, layer ) == 0;

	internal override void Draw( GpuContext context, ViewPass view, MeshLayer layer, int first, int count, ref RenderStats stats ) => meshes.DrawLateCustom( context, view, layer, first, count, ref stats );
}
