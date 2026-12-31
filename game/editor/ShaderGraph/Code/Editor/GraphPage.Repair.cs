using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

internal sealed partial class GraphPage
{
	private sealed class MissingFunction( string path, string[] calls )
	{
		public string Path { get; } = path;
		public string[] Calls { get; } = calls;
		public string Replacement { get; set; }
	}

	// An invalid interface is still editable. Only missing files need a new location.
	internal static bool MissingFunctionFile( GraphNode node )
	{
		try { return !File.Exists( GraphDocument.ResolveFunctionPath( node.FunctionPath ) ); }
		catch ( Exception e ) when ( GraphDocument.IsFunctionReadError( e ) ) { return true; }
	}

	internal void RelocateFunctions()
	{
		var missing = Selection.Where( node => node.Kind == "SubgraphNode" && MissingFunctionFile( node ) )
			.GroupBy( node => node.FunctionPath, StringComparer.OrdinalIgnoreCase )
			.Select( group => new MissingFunction( group.Key, group.Select( node => node.Id ).ToArray() ) ).ToArray();
		if ( missing.Length == 0 ) return;

		var expected = CurrentRevision;
		if ( missing.Length == 1 )
		{
			PickFunction( missing[0], () => _ = RepairFunctionsAsync( missing, expected ) );
			return;
		}

		var popup = new GraphPopup( view, 440, cursor: view.PanelPositionToScreenPosition( view.MousePosition ), embedded: true );
		popup.Style.Padding = 14;
		popup.Style.RowGap = 10;
		popup.Add.Label( "Repair Shader Functions" ).Style.FontWeight = 600;
		var list = popup.Add.Panel();
		list.Style.FlexDirection = FlexDirection.Column;
		list.Style.MaxHeight = 320;
		list.Style.Overflow = OverflowMode.Scroll;
		list.Style.RowGap = 8;
		var actions = popup.Add.Panel();
		actions.Style.JustifyContent = Justify.FlexEnd;
		actions.Style.ColumnGap = 6;
		actions.AddChild( new UI.Button( "Cancel", null, "flatbutton", () => popup.Delete() ) );
		var repair = actions.AddChild( new UI.Button( "Repair", "build", "primarybutton", () =>
		{
			popup.Delete();
			_ = RepairFunctionsAsync( missing, expected );
		} ) );
		repair.Disabled = true;

		foreach ( var function in missing )
		{
			var label = list.Add.Label( function.Path ?? "Missing function" );
			label.Tooltip = function.Path;
			label.Style.WhiteSpace = WhiteSpace.NoWrap;
			label.Style.TextOverflow = TextOverflow.Ellipsis;
			UI.Button choose = null;
			choose = list.AddChild( new UI.Button( "Select Function...", "folder_open", "flatbutton", () => PickFunction( function, () =>
			{
				if ( !popup.IsValid || popup.IsDeleting ) return;
				choose.Text = Path.GetFileName( function.Replacement );
				choose.Tooltip = function.Replacement;
				repair.Disabled = missing.Any( m => m.Replacement == null );
			} ) ) );
		}
		popup.Focus();
	}

	private void PickFunction( MissingFunction function, Action picked )
	{
		var picker = AssetPicker.Create( null, AssetType.FromExtension( "shdrfunc" ), new() { EnableCloud = false, EnableMounts = false } );
		picker.Title = "Relocate Shader Function";
		picker.OnAssetPicked = assets =>
		{
			if ( !IsOpen || !view.IsVisible || assets is not [var asset] ) return;
			function.Replacement = asset.RelativePath;
			picked();
		};
		picker.ShowFor( view );
	}

	private async Task RepairFunctionsAsync( MissingFunction[] missing, string expected )
	{
		try
		{
			var replacements = await Task.WhenAll( missing.Select( m => GraphAssets.LoadFunctionAsync( path, m.Replacement ) ) );
			if ( !IsOpen || !view.IsVisible ) return;
			CheckRevision( expected );
			Edit( "Relocate Shader Functions", () =>
			{
				for ( int i = 0; i < missing.Length; ++i )
					document.ReplaceFunction( replacements[i], missing[i].Calls );
			} );
		}
		catch ( Exception error )
		{
			if ( IsOpen ) Report( error );
		}
	}
}
