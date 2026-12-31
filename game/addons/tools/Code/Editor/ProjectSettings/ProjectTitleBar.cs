using Editor.Utility;
using Editor.Wizards;

namespace Editor;

file class ProjectTitleButton : Widget
{
	Project Project { get; init; }

	private const int ButtonHeight = 28;
	private const int HorizontalPadding = 6;
	private const int LogoSize = 20;
	private const int LogoTextSpacing = 8;
	private const int MaxTextWidth = 200;
	private const int ArrowSize = 14;
	private const int ArrowSpacing = 4;

	Pixmap _placeholderIcon;

	public ProjectTitleButton( Project project )
	{
		Project = project;
		FixedHeight = ButtonHeight;
		Cursor = CursorShape.Finger;
	}

	protected override void OnPaint()
	{
		Theme.DrawHover( LocalRect );

		var contentRect = LocalRect.Shrink( HorizontalPadding, 0 );
		var package = Project.Package;

		// Calculate logo rect on the left side
		var logoRect = new Rect( contentRect.Left, (Height - LogoSize) / 2, LogoSize, LogoSize );

		// Draw project logo
		if ( package?.Thumb != null )
		{
			Paint.SetPen( Color.White );
			Paint.Draw( logoRect, package.Thumb, borderRadius: 4 );
		}
		else
		{
			_placeholderIcon ??= PlaceholderIcon.Generate( Project.Config.Title, 64 );

			Paint.BilinearFiltering = true;
			Paint.SetBrush( Color.White );
			Paint.Draw( logoRect, _placeholderIcon, borderRadius: 4 );
			Paint.BilinearFiltering = false;
		}

		// Adjust text area to not overlap with logo
		var textRect = contentRect;
		textRect.Left = logoRect.Right + LogoTextSpacing;
		textRect.Right -= ArrowSize + ArrowSpacing;

		Paint.ClearBrush();
		Paint.SetPen( Theme.Text );
		SetFont();
		Paint.DrawText( textRect, Paint.GetElidedText( Project.Config.Title, textRect.Width + 1 ), TextFlag.LeftCenter | TextFlag.SingleLine );

		Paint.SetPen( Theme.TextLight );
		Paint.DrawIcon( contentRect, "expand_more", ArrowSize, TextFlag.RightCenter );
	}

	protected override Vector2 SizeHint() => CalculateSize();

	private static void SetFont() => Paint.SetDefaultFont( weight: 500 );

	private Vector2 CalculateSize()
	{
		SetFont();
		var text = MathF.Min( MathF.Ceiling( Paint.MeasureText( Project.Config.Title ).x ), MaxTextWidth );
		return new Vector2( HorizontalPadding * 2 + LogoSize + LogoTextSpacing + text + ArrowSpacing + ArrowSize, ButtonHeight );
	}

	protected override void OnMouseClick( MouseEvent e )
	{
		var menu = new Menu( this );
		menu.AddOption( $"Open in {CodeEditor.Title}", "integration_instructions", CodeEditor.OpenSolution );
		menu.AddOption( $"Open in {(OperatingSystem.IsMacOS() ? "Finder" : "Explorer")}", "folder", () => EditorUtility.OpenFolder( Project.GetRootPath() ) );
		menu.AddSeparator();
		menu.AddOption( "Project Settings", "settings", OpenProjectSettings );

		if ( ProjectPublisher.CanPublish( Project ) )
		{
			menu.AddOption( "Publish..", "backup", () => PublishWizard.Open( Project ) );
			menu.AddOption( "Export..", "save_alt", () => StandaloneWizard.Open( Project ) );
		}

		menu.OpenNextTo( this, WidgetAnchor.BottomEnd );
	}

	[Event( "editor.titlebar.buttons.build" )]
	public static void OnBuildTitleBarButtons( TitleBarButtons titleBarButtons )
	{
		titleBarButtons.Layout.Spacing = 2;
		titleBarButtons.Layout.Margin = new( 0, 0, 8, 0 );

		titleBarButtons.Add( new SceneCompileButton() );

		var network = new TitleBarTool( "wifi" ) { ToolTip = "Network Settings" };
		network.Action = () => NetworkMenu.Open( network );
		titleBarButtons.Add( network );

		titleBarButtons.Add( new TitleBarTool( "settings" ) { ToolTip = "Project Settings", Action = OpenProjectSettings } );
	}

	// After everything else, beside the window's own buttons
	[Event( "editor.titlebar.buttons.build", Priority = 1000 )]
	static void OnBuildProjectButton( TitleBarButtons titleBarButtons )
	{
		titleBarButtons.Layout.AddSpacingCell( 6 );
		titleBarButtons.Add( new ProjectTitleButton( Project.Current ) );
	}

	private static void OpenProjectSettings()
	{
		ProjectSettingsWindow.OpenForProject( Project.Current );
	}
}
