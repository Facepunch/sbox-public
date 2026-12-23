using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

internal sealed class FloatChannels : Panel
{
	private readonly SkeletonDocument _document;
	private readonly UI.TreeView<string> _channels;
	private readonly UI.Label _problem;
	private readonly UI.TextEntry _filter;
	private readonly Action<string> _commit;
	private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

	public FloatChannels( SkeletonDocument document, bool readOnly, string filter, Action<string> changed, Action<string> commit )
	{
		_document = document;
		_commit = commit;
		Style.FlexDirection = FlexDirection.Column;
		Style.FlexShrink = 0;
		var bar = AddChild<UI.Toolbar>();
		bar.AddClass( "animation-section" );
		bar.Add.Label( "Float Channels" );
		bar.AddSpacer();
		bar.AddButton( "", "add", () => Prompt.Name( this, "Channel name", "Add", "", name => Rename( null, name ) ) ).Disabled = readOnly;
		_filter = AddChild( new UI.TextEntry { Text = filter, Icon = "search", Placeholder = "Search channels..." } );
		_filter.OnTextEdited = text => { changed( text ); Filter(); };
		_problem = Add.Label( "" );
		_problem.Style.FontColor = GraphColors.Red;
		_channels = AddChild( new UI.TreeView<string>
		{
			OnRow = (row, channel) =>
			{
				row.Text = channel;
				if ( readOnly || row.UserData != null ) return;
				row.UserData = row.Content.AddChild( new UI.Button( "", "delete", "animation-action", () => RemoveChannel( _channels.GetRowItem( row.RowIndex ) ) ) );
			},
			CanRename = _ => !readOnly,
			OnActivate = name => { if ( !readOnly ) _channels.BeginRename( _channels.GetItemRow( name ) ); },
			OnRename = Rename
		} );
		Filter();
	}

	private IEnumerable<string> Channels => _document.FloatChannelSets.SelectMany( set => set.Channels );

	private void Filter()
	{
		_problem.Style.Display = DisplayMode.None;
		var rows = Channels.Distinct( Names ).Where( name => name.Contains( _filter.Text ?? "", StringComparison.OrdinalIgnoreCase ) )
			.Order( Names ).ToArray();
		_channels.Roots = rows;
		_channels.Style.Height = Math.Min( rows.Length, 8 ) * _channels.RowHeight;
	}

	private void Rename( string previous, string name )
	{
		name = name.Trim();
		if ( name == previous ) return;
		var weights = _document.Masks.SelectMany( mask => mask.FloatChannelWeights );
		var problem = string.IsNullOrEmpty( name ) ? "Enter a channel name."
			: Channels.Any( other => !Names.Equals( other, previous ) && Names.Equals( other, name ) ) ? "A channel with this name already exists."
			: _document.SourceSkeleton?.Bones.Any( bone => Names.Equals( bone.Name, name ) ) == true ? "A channel cannot use a bone's name."
			: previous != null && weights.Any( w => !Names.Equals( w.Channel, previous ) && Names.Equals( w.Channel, name ) ) ? "A mask already has an override with this channel name." : "";
		if ( problem.Length > 0 )
		{
			_problem.Text = problem;
			_problem.Style.Display = DisplayMode.Flex;
			_channels.Refresh();
			return;
		}

		if ( previous == null )
		{
			var set = _document.FloatChannelSets.FirstOrDefault( set => Names.Equals( set.Name, "MorphChannel" ) );
			if ( set == null )
			{
				set = new() { Name = "MorphChannel" };
				_document.FloatChannelSets.Add( set );
			}
			set.Channels.Add( name );
			_filter.Text = "";
			_filter.OnTextEdited( "" );
		}
		else
		{
			foreach ( var set in _document.FloatChannelSets )
				for ( int i = 0; i < set.Channels.Count; ++i )
					if ( Names.Equals( set.Channels[i], previous ) ) set.Channels[i] = name;
			foreach ( var weight in weights )
				if ( Names.Equals( weight.Channel, previous ) ) weight.Channel = name;
			Filter();
		}
		_commit( previous == null ? "Add Float Channel" : "Rename Float Channel" );
		_channels.Select( name );
	}

	private void RemoveChannel( string channel )
	{
		_document.FloatChannelSets.RemoveAll( set => set.Channels.RemoveAll( name => Names.Equals( name, channel ) ) > 0 && set.Channels.Count == 0 );
		foreach ( var mask in _document.Masks )
			mask.FloatChannelWeights.RemoveAll( weight => Names.Equals( weight.Channel, channel ) );
		Filter();
		_commit( "Remove Float Channel" );
	}
}
