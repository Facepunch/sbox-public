using System.Linq;

namespace Editor.MovieMaker;

#nullable enable

/// <summary>
/// Modal dialog listing a model's animations, filtered by name.
/// </summary>
internal sealed class AnimationPickerDialog : Dialog
{
	private readonly IReadOnlyList<string> _names;
	private readonly ListView _list;
	private readonly Action<string> _onPicked;
	private readonly Action? _onCancelled;

	private bool _isPicked;

	/// <summary>
	/// Shows a dialog to pick one of <paramref name="model"/>'s animations. Calls <paramref name="onPicked"/>
	/// with the animation's name, or <paramref name="onCancelled"/> if closed without picking one.
	/// </summary>
	public static void Show( Model model, Action<string> onPicked, Action? onCancelled = null )
	{
		new AnimationPickerDialog( model, onPicked, onCancelled ).Show();
	}

	private AnimationPickerDialog( Model model, Action<string> onPicked, Action? onCancelled )
	{
		_names = model.AnimationNames.Order().ToArray();
		_onPicked = onPicked;
		_onCancelled = onCancelled;

		Window.Title = "Select Animation";
		Window.SetWindowIcon( "local_movies" );
		Window.Size = new Vector2( 400, 500 );
		Window.SetModal( true, true );

		Layout = Layout.Column();
		Layout.Margin = 8;
		Layout.Spacing = 4;

		var filter = Layout.Add( new LineEdit( this )
		{
			PlaceholderText = "Filter Animations..",
			FixedHeight = 25
		} );

		_list = Layout.Add( new ListView( this )
		{
			ItemSize = new Vector2( 0, 25 ),
			ItemPaint = PaintItem,
			ItemActivated = item => Pick( item as string )
		}, 1 );

		filter.TextEdited += text => _list.SetItems( string.IsNullOrWhiteSpace( text )
			? _names
			: _names.Where( x => x.Contains( text, StringComparison.OrdinalIgnoreCase ) ) );

		// Enter picks the first match

		filter.ReturnPressed += () => Pick( _list.Items.FirstOrDefault() as string );

		_list.SetItems( _names );
		filter.Focus();
	}

	private void Pick( string? name )
	{
		if ( name is null ) return;

		_isPicked = true;
		_onPicked( name );

		Close();
	}

	public override void OnDestroyed()
	{
		base.OnDestroyed();

		if ( !_isPicked ) _onCancelled?.Invoke();
	}

	private static void PaintItem( VirtualWidget item )
	{
		if ( item.Object is not string name ) return;

		var rect = item.Rect;

		if ( Paint.HasSelected || Paint.HasMouseOver )
		{
			Paint.ClearPen();
			Paint.SetBrush( Paint.HasSelected ? Theme.SelectedBackground : Color.White.WithAlpha( 0.06f ) );
			Paint.DrawRect( rect, 2 );
		}

		Paint.SetDefaultFont();
		Paint.SetPen( Paint.HasSelected ? Color.White : Color.White.Darken( 0.2f ) );
		Paint.DrawText( rect.Shrink( 8, 0 ), name, TextFlag.LeftCenter );
	}
}
