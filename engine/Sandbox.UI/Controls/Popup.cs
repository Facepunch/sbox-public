using Microsoft.AspNetCore.Components;
using Sandbox.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;


using Sandbox.UI.Construct;
namespace Sandbox.UI;

public partial class Popup : BasePopup
{
	/// <summary>
	/// Optional anchor in the source surface's pixels, for a caret or other part of a panel.
	/// Anchored popups flip above or below this rectangle to fit the available space.
	/// </summary>
	public Rect? AnchorRect { get; set; }

	/// <summary>
	/// Whether a popup window receives keyboard input instead of its source window.
	/// Disable this for suggestions that should leave typing in the original text entry.
	/// </summary>
	public bool TakesKeyboardFocus { get; set; } = true;

	/// <summary>
	/// Whether a popup window lets mouse and keyboard input pass through, like a tooltip.
	/// Set before opening the popup.
	/// </summary>
	public bool IgnoresInput { get; set; }
	/// <summary>
	/// Which panel triggered this popup. Set by <see cref="SetPositioning"/> or the constructor.
	/// </summary>
	public Panel PopupSource { get; set; }

	/// <summary>
	/// Keep the popup that opened this one visible while its options are in use.
	/// </summary>
	protected override BasePopup ParentPopup => PopupSource?.AncestorsAndSelf.OfType<BasePopup>().FirstOrDefault();

	/// <summary>
	/// A popup belongs to the panel that opened it, the same way its keys go there.
	/// </summary>
	internal override Panel FocusOwner => PopupSource.IsValid() ? PopupSource : Parent;

	/// <summary>
	/// Currently selected option in the popup. Used internally for keyboard navigation.
	/// </summary>
	public Panel SelectedChild { get; set; }

	/// <summary>
	/// Positioning mode for this popup.
	/// </summary>
	public PositionMode Position { get; set; }

	/// <summary>
	/// Offset away from <see cref="PopupSource"/> based on <see cref="Position"/>.
	/// </summary>
	public float PopupSourceOffset { get; set; }

	/// <summary>
	/// If true, will close this popup when the <see cref="PopupSource"/> is hidden.
	/// </summary>
	public bool CloseWhenParentIsHidden { get; set; } = false;

	/// <summary>
	/// What's showing this popup, when it's in an OS window of its own rather than floating in
	/// the root. Null means the popup positions itself.
	/// </summary>
	internal IPopupHost Host { get; private set; }

	/// <summary>
	/// Dictates where a <see cref="Popup"/> is positioned.
	/// </summary>
	public enum PositionMode
	{
		/// <summary>
		/// To the left of the source panel, centered.
		/// </summary>
		Left,

		/// <summary>
		/// To the right of the source panel, centered.
		/// </summary>
		Right,

		/// <summary>
		/// To the left of the source panel, aligned to the bottom.
		/// </summary>
		LeftBottom,

		/// <summary>
		/// To the right of the source panel, aligned to the bottom.
		/// </summary>
		RightBottom,

		/// <summary>
		/// To the right of the source panel, aligned to the top. Where a submenu goes.
		/// </summary>
		RightTop,

		/// <summary>
		/// Above the source panel, aligned to the left.
		/// </summary>
		AboveLeft,

		/// <summary>
		/// Above the source panel, aligned to the right.
		/// </summary>
		AboveRight,

		/// <summary>
		/// Below the source panel, aligned to the left.
		/// </summary>
		BelowLeft,

		/// <summary>
		/// Below the source panel, centered horizontally.
		/// </summary>
		BelowCenter,

		/// <summary>
		/// Below the source panel, aligned to the right.
		/// </summary>
		BelowRight,

		/// <summary>
		/// Below the source panel, stretch to the width of the <see cref="Popup.PopupSource"/>.
		/// </summary>
		BelowStretch,

		/// <summary>
		/// Above, centered
		/// </summary>
		AboveCenter,

		/// <summary>
		/// Position where the mouse cursor is currently
		/// </summary>
		UnderMouse
	}

	public Popup()
	{

	}

	/// <inheritdoc cref="SetPositioning"/>
	public Popup( Panel sourcePanel, PositionMode position, float offset )
	{
		SetPositioning( sourcePanel, position, offset );
	}

	/// <summary>
	/// Sets <see cref="PopupSource"/>, <see cref="Position"/> and <see cref="PopupSourceOffset"/>.
	/// Applies relevant CSS classes.
	/// </summary>
	/// <param name="sourcePanel">Which panel triggered this popup.</param>
	/// <param name="position">Desired positioning mode.</param>
	/// <param name="offset">Offset away from the <paramref name="sourcePanel"/>.</param>
	public void SetPositioning( Panel sourcePanel, PositionMode position, float offset )
	{
		PopupSource = sourcePanel;
		Position = position;
		PopupSourceOffset = offset;

		AddClass( "popup-panel" );

		// The surface may want popups in windows of their own - then it's the window that's
		// positioned, and the popup just fills it
		Host = sourcePanel.UISystem.PopupHost;

		if ( Host is not null )
		{
			AddClass( "measured-position" );
			Host.ShowPopup( this, sourcePanel, position, offset );
		}
		else
		{
			Parent = sourcePanel.FindPopupPanel();
			PositionMe( true );
		}

		switch ( Position )
		{
			case PositionMode.Left:
				AddClass( "left" );
				break;

			case PositionMode.Right:
				AddClass( "right" );
				break;

			case PositionMode.LeftBottom:
				AddClass( "left-bottom" );
				break;

			case PositionMode.RightBottom:
				AddClass( "right-bottom" );
				break;

			case PositionMode.RightTop:
				AddClass( "right-top" );
				break;

			case PositionMode.AboveLeft:
				AddClass( "above-left" );
				break;

			case PositionMode.AboveCenter:
				AddClass( "above-center" );
				break;

			case PositionMode.AboveRight:
				AddClass( "above-right" );
				break;

			case PositionMode.BelowLeft:
				AddClass( "below-left" );
				break;

			case PositionMode.BelowCenter:
				AddClass( "below-center" );
				break;

			case PositionMode.BelowRight:
				AddClass( "below-right" );
				break;

			case PositionMode.BelowStretch:
				AddClass( "below-stretch" );
				break;
		}
	}

	/// <summary>
	/// Header panel that holds <see cref="TitleLabel"/> and <see cref="IconPanel"/>.
	/// </summary>
	protected Panel Header;

	/// <summary>
	/// Label that dispalys <see cref="Title"/>.
	/// </summary>
	protected Label TitleLabel;

	/// <summary>
	/// Panel that dispalys <see cref="Icon"/>.
	/// </summary>
	protected IconPanel IconPanel;

	void CreateHeader()
	{
		if ( Header.IsValid() ) return;

		Header = Add.Panel( "header" );

		IconPanel = Header.Add.Icon( null );
		TitleLabel = Header.Add.Label( null, "title" );
	}

	/// <summary>
	/// If set, will add an unselectable header with given text and <see cref="Icon"/>.
	/// </summary>
	public string Title
	{
		get => TitleLabel?.Text;
		set
		{
			CreateHeader();
			TitleLabel.Text = value;
		}
	}

	/// <summary>
	/// If set, will add an unselectable header with given icon and <see cref="Title"/>.
	/// </summary>
	public string Icon
	{
		get => IconPanel?.Text;
		set
		{
			CreateHeader();
			IconPanel.Text = value;
		}
	}

	/// <summary>
	/// Closes all panels, marks this one as a success and closes it.
	/// </summary>
	public void Success()
	{
		AddClass( "success" );
		Popup.CloseAll();
	}

	/// <summary>
	/// Closes all panels, marks this one as a failure and closes it.
	/// </summary>
	public void Failure()
	{
		AddClass( "failure" );
		Popup.CloseAll();
	}

	/// <summary>
	/// Add an option to this popup with given text and click action.
	/// </summary>
	public Panel AddOption( string text, Action action = null )
	{
		return AddOption( text, null, action );
	}

	/// <summary>
	/// Add an option to this popup with given text, icon and click action.
	/// </summary>
	public Panel AddOption( string text, string icon, Action action = null )
	{
		return AddChild( new Button( text, icon, () =>
		{
			CloseAll( ParentPopup );
			action?.Invoke();
		} ) );
	}

	/// <summary>
	/// Move selection in given direction.
	/// </summary>
	/// <param name="dir">Positive numbers move selection downwards, negative - upwards.</param>
	public void MoveSelection( int dir )
	{
		var currentIndex = GetChildIndex( SelectedChild );

		if ( currentIndex >= 0 ) currentIndex += dir;
		else if ( currentIndex < 0 ) currentIndex = dir == 1 ? 0 : -1;

		SelectedChild?.SetClass( "active", false );
		SelectedChild = GetChild( currentIndex, true );
		SelectedChild?.SetClass( "active", true );
	}

	public override void Tick()
	{
		base.Tick();

		if ( !this.IsValid() ) return;

		if ( CloseWhenParentIsHidden && !PopupSource.IsValid() )
		{
			Delete();
			return;
		}

		if ( Host is null ) PositionMe( false );
		else Host.UpdatePopup( this );
	}

	/// <summary>
	/// Keys the popup doesn't use go to the panel that opened it, and up its tree from there - a
	/// popup floats in the root, or in a window of its own, so its parent chain isn't its owner's.
	/// </summary>
	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( PopupSource.IsValid() ) PopupSource.OnButtonTyped( e );
		else base.OnButtonTyped( e );
	}

	public override void Delete( bool immediate = false )
	{
		// The window it's in goes with it. The host's teardown may delete us again on the way
		var host = Host;
		Host = null;
		host?.HidePopup( this );

		base.Delete( immediate );
	}

	public override void OnLayout( ref Rect layoutRect )
	{
		if ( Host is not null ) return;

		var size = ScreenSurfaceSize;
		if ( size.x < 1 || size.y < 1 ) return;

		var padding = 10;
		var h = size.y - padding;
		var w = size.x - padding;

		if ( layoutRect.Bottom > h )
		{
			layoutRect.Top -= layoutRect.Bottom - h;
			layoutRect.Bottom -= layoutRect.Bottom - h;
		}

		if ( layoutRect.Right > w )
		{
			layoutRect.Left -= layoutRect.Right - w;
			layoutRect.Right -= layoutRect.Right - w;
		}
	}

	void PositionMe( bool isInitial )
	{
		SetClass( "measured-position", AnchorRect.HasValue );
		if ( AnchorRect is { } anchor )
		{
			var scale = PopupSource.ScaleFromScreen;
			var bounds = new Rect( 0, ScreenSurfaceSize * scale );
			var position = AnchorPosition( anchor * scale, Box.Rect.Size * scale, bounds, Position, PopupSourceOffset );
			Style.Left = position.x;
			Style.Top = position.y;
			Style.MaxWidth = bounds.Width;
			Style.MaxHeight = bounds.Height;
			return;
		}

		var rect = PopupSource.Box.Rect * PopupSource.ScaleFromScreen;

		var surface = ScreenSurfaceSize;
		var w = surface.x * PopupSource.ScaleFromScreen;
		var h = surface.y * PopupSource.ScaleFromScreen;

		if ( surface.y > 100 )
			Style.MaxHeight = surface.y - 50;

		switch ( Position )
		{
			case PositionMode.Left:
				{
					Style.Left = null;
					Style.Right = ((w - rect.Left) + PopupSourceOffset);
					Style.Top = rect.Top + rect.Height * 0.5f;
					break;
				}
			case PositionMode.Right:
				{
					Style.Right = null;
					Style.Left = rect.Right + PopupSourceOffset;
					Style.Top = rect.Top + rect.Height * 0.5f;
					break;
				}
			case PositionMode.RightBottom:
				{
					Style.Right = null;
					Style.Left = rect.Right + PopupSourceOffset;
					Style.Top = null;
					Style.Bottom = (h - rect.Bottom);
					break;
				}
			case PositionMode.LeftBottom:
				{
					Style.Left = null;
					Style.Right = ((w - rect.Left) + PopupSourceOffset);
					Style.Top = null;
					Style.Bottom = (h - rect.Bottom);
					break;
				}
			case PositionMode.RightTop:
				{
					Style.Right = null;
					Style.Left = rect.Right + PopupSourceOffset;
					Style.Top = rect.Top;
					break;
				}

			case PositionMode.AboveLeft:
				{
					Style.Left = rect.Left;
					Style.Bottom = (Parent.Box.Rect * Parent.ScaleFromScreen).Height - rect.Top + PopupSourceOffset;
					break;
				}

			case PositionMode.AboveCenter:
				{
					Style.Left = rect.Left + rect.Width * 0.5f;
					Style.Bottom = (Parent.Box.Rect * Parent.ScaleFromScreen).Height - rect.Top + PopupSourceOffset;
					break;
				}

			case PositionMode.AboveRight:
				{
					Style.Left = null;
					Style.Right = (Parent.Box.Rect * Parent.ScaleFromScreen).Width - rect.Right;
					Style.Bottom = (Parent.Box.Rect * Parent.ScaleFromScreen).Height - rect.Top + PopupSourceOffset;
					break;
				}

			case PositionMode.BelowLeft:
				{
					Style.Left = rect.Left;
					Style.Top = rect.Bottom + PopupSourceOffset;
					break;
				}

			case PositionMode.BelowCenter:
				{
					Style.Left = rect.Center.x; // centering is done via styles
					Style.Top = rect.Bottom + PopupSourceOffset;
					break;
				}

			case PositionMode.BelowRight:
				{
					Style.Left = null;
					Style.Right = (Parent.Box.Rect * Parent.ScaleFromScreen).Width - rect.Right;
					Style.Top = rect.Bottom + PopupSourceOffset;
					break;
				}

			case PositionMode.BelowStretch:
				{
					Style.Left = rect.Left;
					Style.Width = rect.Width;
					Style.Top = rect.Bottom + PopupSourceOffset;
					break;
				}

			case PositionMode.UnderMouse:
				{
					if ( isInitial )
					{
						Style.Left = ScreenMousePosition.x * PopupSource.ScaleFromScreen;
						Style.Top = (ScreenMousePosition.y + PopupSourceOffset) * PopupSource.ScaleFromScreen;
					}
					break;
				}
		}

		Style.Dirty();
	}
}
