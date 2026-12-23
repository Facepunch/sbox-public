namespace Editor.AnimGraph;

internal static class ParameterUsagePopup
{
	public static void Open( Window window, IParameter parameter )
	{
		var references = window.GetParameterUsages( parameter );
		var usages = new List<ChoicePopup.Choice>();
		var consumers = window.Graph.AllNodes
			.SelectMany( node => node.Inputs )
			.Where( input => input.ConnectedOutput is not null )
			.ToLookup( input => input.ConnectedOutput.Node, input => input.Node );

		foreach ( var group in references.GroupBy( node => node.Graph )
			.OrderBy( group => window.GetNodePath( group.First() ), StringComparer.OrdinalIgnoreCase ) )
		{
			var path = window.GetNodePath( group.First() );
			foreach ( var node in group.OrderBy( node => node.Position.y ).ThenBy( node => node.Position.x ) )
			{
				var targets = consumers[node].Distinct().Select( target => target.DisplayInfo.Name ).ToArray();
				var title = targets.Length == 0
					? $"{node.DisplayInfo.Name} (not connected)"
					: $"{node.DisplayInfo.Name} -> {string.Join( ", ", targets )}";
				var icon = targets.Length == 0 ? "link_off" : node.DisplayInfo.Icon ?? AnimParameterUI.Icon( parameter.Type );
				usages.Add( new( title, icon, path, () => window.NavigateToNode( node.Identifier ) ) );
			}
		}
		new ChoicePopup( window, $"Find usages of {parameter.Name} ({usages.Count})", usages );
	}
}
