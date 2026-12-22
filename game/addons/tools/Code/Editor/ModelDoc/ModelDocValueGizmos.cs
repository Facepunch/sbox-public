using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;

namespace Editor.ModelDoc;

internal sealed partial class ModelDocPreview
{
	private static readonly string[] s_radiusSuffixes = ["radius", "range", "distance", "dist"];

	private void DrawValueGizmos( ModelDocNode node )
	{
		if ( !View.ValueGizmos )
			return;

		var origin = GetParentBoneTransform( node ).Position;
		if ( origin == Vector3.Zero && _model is not null && !_model.IsError )
			origin = _modelObject.WorldTransform.PointToWorld( _model.RenderBounds.Center );

		using var scope = Gizmo.Scope( "ValueGizmos" );
		Gizmo.Draw.IgnoreDepth = true;

		var index = 0;
		foreach ( var (name, radius) in ReadRadiusMembers( node ) )
		{
			if ( radius <= 0 )
				continue;

			Gizmo.Draw.Color = Color.Orange.WithAlpha( 0.35f );
			Gizmo.Draw.LineSphere( origin, radius, 24 );

			Gizmo.Draw.Color = Color.Orange;
			Gizmo.Draw.ScreenText( $"{ModelDocPropertyAdapter.GetDisplayName( name )}: {radius:0.#}",
				origin + Vector3.Up * radius, new Vector2( 0, index++ * -14 ), size: 11 );
		}
	}

	private static IEnumerable<(string Name, float Radius)> ReadRadiusMembers( ModelDocNode node )
	{
		foreach ( var member in node.Members )
		{
			if ( member.Name == "game_keys" && member.Value is Kv3ObjectValue keys )
			{
				foreach ( var key in keys.Members )
				{
					if ( IsRadius( key.Name ) && ModelDocKv3Bridge.IsNumber( key.Value ) )
						yield return (key.Name, ModelDocKv3Read.Number( key.Value ));
				}

				continue;
			}

			if ( IsRadius( member.Name ) && ModelDocKv3Bridge.IsNumber( member.Value ) )
				yield return (member.Name, ModelDocKv3Read.Number( member.Value ));
		}
	}

	private static bool IsRadius( string name ) =>
		s_radiusSuffixes.Any( suffix => name.EndsWith( suffix, StringComparison.OrdinalIgnoreCase ) );
}
