using Sandbox.UI;

namespace Sandbox.Diagnostics;

/// <summary>
/// The dev tools' look. Self contained, because the game has none of the editor's stylesheets to lean on.
/// <para>
/// A tool pane, not a page: neutral greys, flat sections under header bands, numbers in tables. Colour is kept for
/// status - a value that's out of line goes amber or red - and for telling series apart in a chart.
/// </para>
/// </summary>
internal static class DevToolsStyles
{
	internal static readonly Color Good = Color.Parse( "#7CC46A" ).Value;
	internal static readonly Color Warning = Color.Parse( "#E8B04A" ).Value;
	internal static readonly Color Bad = Color.Parse( "#E45A4C" ).Value;
	internal static readonly Color Text = Color.Parse( "#D9D9D9" ).Value;
	internal static readonly Color Bright = Color.Parse( "#F2F2F2" ).Value;
	internal static readonly Color Dim = Color.Parse( "#8C8C8C" ).Value;
	internal static readonly Color Faint = Color.Parse( "#5E5E5E" ).Value;
	internal static readonly Color Line = Color.Parse( "#2B2B2B" ).Value;
	internal static readonly Color Raised = Color.Parse( "#242424" ).Value;
	internal static readonly Color Plot = Color.Parse( "#111111" ).Value;

	/// <summary>
	/// The frame chart's series. CPU work is the bar, the GPU a line over it.
	/// </summary>
	internal static readonly Color Cpu = Color.Parse( "#B3B3B3" ).Value;
	internal static readonly Color GcPause = Color.Parse( "#B0609A" ).Value;
	internal static readonly Color Gpu = Color.Parse( "#E0823D" ).Value;
	internal static readonly Color CapWait = Color.Parse( "#333333" ).Value;
	internal static readonly Color SelfCost = Color.Parse( "#686868" ).Value;

	/// <summary>
	/// GC pause kinds in <see cref="Profiler.GcPauseKind"/> order: Gen 0, Gen 1, Gen 2 (also the frame chart's GC pause), background,
	/// runtime suspend. Muted, off the status and series colours.
	/// </summary>
	internal static readonly Color[] GcKinds =
	[
		Color.Parse( "#7088A8" ).Value, Color.Parse( "#8073B0" ).Value, GcPause, Color.Parse( "#6E8C93" ).Value, Dim,
	];

	/// <summary>
	/// For series that need telling apart - GPU pass families, timeline scopes. Muted, and kept off the status colours.
	/// </summary>
	internal static readonly Color[] Series =
	[
		Color.Parse( "#C2A46E" ).Value, Color.Parse( "#8FAE6B" ).Value, Color.Parse( "#C47F63" ).Value, Color.Parse( "#A98BB3" ).Value,
		Color.Parse( "#78AA9A" ).Value, Color.Parse( "#C9B45A" ).Value, Color.Parse( "#9C9C9C" ).Value, Color.Parse( "#B88F8F" ).Value,
	];

	/// <summary>
	/// A GPU pass's colour, by what it does (<see cref="DevTools.KindOf"/>): from the series palette, so the timeline and the
	/// pass tree's swatches agree.
	/// </summary>
	internal static Color PassColor( DevTools.PassKind kind ) => kind switch
	{
		DevTools.PassKind.Depth => Series[0],
		DevTools.PassKind.Opaque => Series[1],
		DevTools.PassKind.Translucent => Series[2],
		DevTools.PassKind.Post => Series[4],
		DevTools.PassKind.Ui => Series[7],
		_ => Series[6],
	};

	internal static string PassKindName( DevTools.PassKind kind ) => kind switch
	{
		DevTools.PassKind.Depth => "depth, shadows",
		DevTools.PassKind.Opaque => "opaque",
		DevTools.PassKind.Translucent => "translucent",
		DevTools.PassKind.Post => "post, compute",
		DevTools.PassKind.Ui => "ui",
		_ => "other",
	};

	/// <summary>
	/// The main thread categories, muted like the rest. The ones that usually carry the frame get colours of their own;
	/// the rest share greys.
	/// </summary>
	internal static Color Category( PerformanceStats.Timings timing ) => timing.Name switch
	{
		"Render" => Color.Parse( "#8FAE6B" ).Value,
		"Update" => Color.Parse( "#78AA9A" ).Value,
		"Physics" => Color.Parse( "#C47F63" ).Value,
		"Animation" => Color.Parse( "#A98BB3" ).Value,
		"UI" => Color.Parse( "#C2A46E" ).Value,
		"Network" => Color.Parse( "#B88F8F" ).Value,
		"Particles" => Color.Parse( "#C9B45A" ).Value,
		"GcPause" => GcPause,
		"Audio" => Color.Parse( "#9C9C9C" ).Value,
		_ => Color.Parse( "#7A7A7A" ).Value,
	};

	/// <summary>
	/// What a category is called on screen.
	/// </summary>
	internal static string CategoryName( PerformanceStats.Timings timing ) => timing.Name == "GcPause" ? "GC pause" : timing.Name;

	internal static Color For( DevTools.Severity severity ) => severity switch
	{
		DevTools.Severity.Good => Good,
		DevTools.Severity.Info => Dim,
		DevTools.Severity.Warning => Warning,
		_ => Bad,
	};

	internal static string ClassFor( DevTools.Severity severity ) => severity switch
	{
		DevTools.Severity.Good => "good",
		DevTools.Severity.Info => "info",
		DevTools.Severity.Warning => "warning",
		_ => "bad",
	};

	static StyleSheet _sheet;
	internal static StyleSheet Sheet => _sheet ??= StyleSheet.FromString( Styles, "devtools" );

	const string Styles = """
		$chrome: #0e0e0e;
		$bg: #161616;
		$band: #1e1e1e;
		$plot: #111111;
		$line: #2b2b2b;
		$line-soft: #212121;
		$hover: #242424;
		$text: #d9d9d9;
		$bright: #f2f2f2;
		$dim: #8c8c8c;
		$faint: #5e5e5e;
		$good: #7cc46a;
		$warn: #e8b04a;
		$bad: #e45a4c;

		.devtools-root
		{
			font-family: Inter;
			font-size: 12px;
			color: $text;
			pointer-events: none;
		}

		//
		// Shell: one strip with the tabs and the buttons, then the page
		//

		// The whole of a window of its own. Opaque: translucent, faint copies of earlier frames showed through it - not
		// from the swap chain, which is cleared every frame; the cause isn't pinned down
		.devtools
		{
			width: 100%;
			height: 100%;
			flex-direction: column;
			background-color: $bg;
			pointer-events: all;
			overflow: hidden;
		}

		.devtools .strip
		{
			flex-shrink: 0;
			height: 30px;
			align-items: stretch;
			background-color: $chrome;
			border-bottom: 1px solid $line;
		}

		// The frame rate at the right of the tabs, on every tab
		.devtools .strip-fps
		{
			flex-shrink: 0;
			align-items: center;
			padding: 0px 10px;
			color: $text;
			font-family: Roboto Mono;
			white-space: nowrap;
		}

		.devtools .strip-fps.warning { color: $warn; }
		.devtools .strip-fps.bad { color: $bad; }

		.devtools .tabs
		{
			flex-grow: 1;
			flex-shrink: 1;
			min-width: 0px;
			overflow: hidden;
		}

		.devtools .tab
		{
			flex-shrink: 0;
			padding: 0px 11px;
			align-items: center;
			color: $dim;
			cursor: pointer;
			border-right: 1px solid $line-soft;
		}

		.devtools .tab:hover
		{
			color: $text;
			background-color: $hover;
		}

		.devtools .tab.active
		{
			color: $bright;
			background-color: $bg;
		}

		.devtools .strip .grow
		{
			flex-grow: 1;
		}

		.devtools .host-controls
		{
			flex-shrink: 0;
			align-items: stretch;
		}

		.devtools .host-controls .divider
		{
			width: 1px;
			margin: 7px 3px;
			background-color: $line;
		}

		// A label: text-align centres its glyph across the button, align-items down it
		.devtools .icon-button
		{
			width: 32px;
			text-align: center;
			align-items: center;
			color: $dim;
			font-family: Material Symbols Outlined;
			font-size: 16px;
			cursor: pointer;
		}

		.devtools .icon-button:hover
		{
			background-color: $hover;
			color: $bright;
		}

		.devtools .icon-button.active
		{
			color: $bright;
			background-color: $hover;
		}

		.devtools .icon-button.close:hover
		{
			background-color: #c42b1c;
			color: white;
		}

		// Docked along the bottom of the game window, under a grip that drags its height. A little of the game shows
		// through; a window of its own stays opaque
		.game-dock
		{
			position: absolute;
			left: 0px;
			right: 0px;
			bottom: 0px;
			flex-direction: column;
			pointer-events: all;
			opacity: 0.96;
		}

		.game-dock > .devtools
		{
			height: auto;
			flex-grow: 1;
			min-height: 0px;
		}

		.game-dock .dock-grip
		{
			flex-shrink: 0;
			height: 4px;
			background-color: $line;
			cursor: ns-resize;
		}

		.game-dock .dock-grip:hover, .game-dock .dock-grip.dragging
		{
			background-color: $faint;
		}

		// The strip buttons' menus. Popups: in a window of their own from a popped out dev tools, so nothing here can
		// lean on being inside .devtools. Every root loads the base popup look, rounded and animated; this beats it
		.popup-panel.devtools-menu
		{
			position: absolute;
			flex-direction: column;
			min-width: 220px;
			padding: 4px 0px;
			background-color: $band;
			border: 1px solid $line;
			border-radius: 0px;
			box-shadow: none;
			transition: none;
			font-family: Inter;
			font-size: 12px;
			color: $text;
			pointer-events: all;
			overflow-y: scroll;
		}

		.devtools-menu .menu-section
		{
			flex-shrink: 0;
			padding: 6px 10px 3px 10px;
			color: $faint;
			font-size: 11px;
		}

		.devtools-menu .menu-row
		{
			flex-shrink: 0;
			height: 24px;
			align-items: center;
			gap: 6px;
			padding: 0px 10px 0px 6px;
			cursor: pointer;
		}

		.devtools-menu .menu-row:hover
		{
			background-color: $hover;
			color: $bright;
		}

		.devtools-menu .menu-row.selected
		{
			color: $bright;
		}

		.devtools-menu .menu-row.disabled
		{
			color: $faint;
			cursor: default;
		}

		.devtools-menu .menu-row.disabled:hover
		{
			background-color: transparent;
		}

		.devtools-menu .menu-row.stepper
		{
			cursor: default;
		}

		.devtools-menu .menu-check, .devtools-menu .menu-icon, .devtools-menu .menu-step
		{
			flex-shrink: 0;
			width: 16px;
			text-align: center;
			font-family: Material Symbols Outlined;
			font-size: 14px;
			color: $dim;
		}

		.devtools-menu .menu-text
		{
			flex-grow: 1;
			white-space: nowrap;
		}

		.devtools-menu .menu-step
		{
			width: 22px;
			height: 22px;
			align-items: center;
			cursor: pointer;
		}

		.devtools-menu .menu-step:hover
		{
			background-color: $line;
			color: $bright;
		}

		.devtools-menu .menu-value
		{
			min-width: 34px;
			text-align: center;
			font-family: Roboto Mono;
		}

		.devtools .body
		{
			flex-grow: 1;
			flex-shrink: 1;
			min-height: 0px;
			flex-direction: row;
		}

		.devtools .workspace
		{
			flex-grow: 1;
			flex-shrink: 1;
			min-height: 0px;
			min-width: 0px;
			flex-direction: column;
		}

		// Issue counts in the strip, the way dev tools count errors and warnings
		.devtools .badges
		{
			flex-shrink: 0;
			align-items: center;
			gap: 10px;
			padding: 0px 10px;
			cursor: pointer;
			font-family: Roboto Mono;
		}

		.devtools .badges:hover
		{
			background-color: $hover;
		}

		.devtools .badge
		{
			align-items: center;
			gap: 3px;
		}

		.devtools .badge-icon
		{
			font-family: Material Symbols Outlined;
			font-size: 15px;
		}

		.devtools .badge.bad { color: $bad; }
		.devtools .badge.warning { color: $warn; }

		.devtools .section-title.bad { color: $bad; }

		// The budget ruler
		.devtools .budget
		{
			flex-shrink: 0;
			height: 176px;
			cursor: pointer;
		}

		// Overview: the frame on one line, recent frames, what's out of line, the counters, then the ruler
		.devtools .page.glance
		{
			grid-template-columns: minmax(0, 1fr);
		}

		.devtools .stat-line
		{
			flex-direction: row;
			flex-shrink: 0;
			min-width: 0px;
			border-bottom: 1px solid $line;
		}

		.devtools .stat
		{
			flex-direction: row;
			align-items: flex-end;
			gap: 6px;
			min-width: 0px;
			padding: 8px 18px 8px 12px;
			border-right: 1px solid $line-soft;
		}

		.devtools .stat.link
		{
			cursor: pointer;
		}

		.devtools .stat.link:hover
		{
			background-color: $hover;
		}

		.devtools .stat-key
		{
			color: $dim;
			padding-bottom: 5px;
			margin-right: 4px;
			white-space: nowrap;
		}

		.devtools .stat-value
		{
			font-family: Roboto Mono;
			font-size: 24px;
			font-weight: 600;
			color: $bright;
			white-space: nowrap;
		}

		.devtools .stat-unit
		{
			color: $dim;
			padding-bottom: 5px;
			white-space: nowrap;
		}

		.devtools .stat.warning .stat-value { color: $warn; }
		.devtools .stat.bad .stat-value { color: $bad; }

		.devtools .stat.stat-verdict
		{
			flex-grow: 1;
			border-right: 0px solid transparent;
		}

		.devtools .stat.stat-verdict .stat-value
		{
			font-family: Inter;
			font-size: 18px;
			padding-bottom: 2px;
		}

		.devtools .glance-history
		{
			flex-shrink: 0;
			height: 40px;
			margin: 6px 12px;
			cursor: pointer;
		}

		// Rendering: GPU history, the pass tree beside the picked pass, the timeline, the counters
		.devtools .render-history
		{
			flex-direction: row;
			flex-shrink: 0;
			align-items: flex-end;
			height: 48px;
			padding: 6px 12px 6px 10px;
			gap: 10px;
			border-bottom: 1px solid $line;
		}

		.devtools .render-history-key
		{
			flex-shrink: 0;
			width: 44px;
			color: $dim;
			font-size: 11px;
		}

		.devtools .render-history .sparkline
		{
			flex-grow: 1;
			height: 36px;
			cursor: pointer;
		}

		.devtools .pass-split
		{
			display: grid;
			grid-template-columns: minmax(0, 1fr) 340px;
			min-width: 0px;
		}

		.devtools.narrow .pass-split
		{
			grid-template-columns: minmax(0, 1fr);
		}

		.devtools .pass-detail
		{
			border-left: 1px solid $line;
		}

		.devtools .pass-detail .facts
		{
			grid-template-columns: minmax(0, 1fr);
			border-bottom: 0px solid transparent;
		}

		.devtools .pass-chart
		{
			flex-shrink: 0;
			flex-direction: column;
			height: 44px;
			padding: 6px 10px;
		}

		.devtools .pass-chart .sparkline
		{
			flex-grow: 1;
		}

		.devtools .pass-filter
		{
			flex-shrink: 0;
			width: 160px;
			height: 18px;
			padding: 0px 6px;
			background-color: $bg;
			border: 1px solid $line;
			font-family: Roboto Mono;
			font-size: 11px;
			color: $text;
			align-items: center;
		}

		.devtools .pass-filter:focus
		{
			border: 1px solid $faint;
		}

		.devtools .head-button
		{
			flex-shrink: 0;
			padding: 2px 10px;
			margin-left: 4px;
			color: $text;
			font-size: 11px;
			font-weight: 600;
			background-color: #2e2e2e;
			border: 1px solid #484848;
			border-radius: 3px;
			cursor: pointer;
		}

		.devtools .head-button:hover
		{
			color: $bright;
			background-color: #3d3d3d;
			border: 1px solid #5e5e5e;
		}

		.devtools .head-button:active
		{
			background-color: #262626;
		}

		// An icon in front of a button's text
		.devtools .button-icon
		{
			font-family: Material Symbols Outlined;
			font-size: 14px;
			font-weight: 400;
			margin-right: 5px;
		}

		.devtools .data-row.heading > .cell
		{
			color: $text;
			font-weight: 600;
		}

		.devtools .pass-skipped
		{
			flex-shrink: 0;
			padding: 4px 10px;
			color: $faint;
			cursor: pointer;
		}

		.devtools .pass-skipped:hover
		{
			color: $bright;
		}

		.devtools .frame-timeline
		{
			flex-shrink: 0;
			margin: 6px 0px 6px 0px;
		}

		.devtools .page-scroll
		{
			flex-grow: 1;
			flex-shrink: 1;
			min-height: 0px;
			flex-direction: column;
			overflow-y: scroll;
			overflow-x: hidden;
		}

		// A tab that scrolls itself - the console, a list - takes the page's height instead
		.devtools .page-scroll.fill
		{
			overflow-y: hidden;
		}

		.devtools .page.fills
		{
			display: flex;
			flex-direction: column;
			flex-grow: 1;
			flex-shrink: 1;
			min-height: 0px;
		}

		//
		// Pages: sections stacked edge to edge, split into columns where there's room
		//

		// Sections flow into columns rather than down: the dev tools are wide and short
		.devtools .page
		{
			display: grid;
			grid-template-columns: repeat(auto-fill, minmax(440px, 1fr));
			grid-auto-rows: auto;
			flex-shrink: 0;
			min-width: 0px;
		}

		.devtools .split
		{
			display: grid;
			grid-template-columns: repeat(auto-fit, minmax(300px, 1fr));
			grid-auto-rows: auto;
			min-width: 0px;
			margin-left: -1px;
		}

		.devtools .split > .section
		{
			border-left: 1px solid $line;
		}

		.devtools .span-all
		{
			grid-column: 1 / -1;
		}

		.devtools .good { color: $good; }
		.devtools .info { color: $dim; }
		.devtools .warning { color: $warn; }
		.devtools .bad { color: $bad; }
		.devtools .dim { color: $dim; }
		.devtools .faint { color: $faint; }

		.devtools .quiet
		{
			color: $faint;
			padding: 6px 10px;
		}

		//
		// Section: a header band, then its content
		//

		.devtools .section
		{
			flex-direction: column;
			min-width: 0px;
			border-bottom: 1px solid $line;
		}

		.devtools .section-head
		{
			flex-shrink: 0;
			align-items: center;
			gap: 8px;
			height: 24px;
			padding: 0px 10px;
			background-color: $band;
			border-bottom: 1px solid $line-soft;
		}

		.devtools .section-title
		{
			flex-shrink: 0;
			color: $text;
			font-weight: 600;
		}

		.devtools .section-aside
		{
			flex-grow: 1;
			flex-shrink: 1;
			min-width: 0px;
			justify-content: flex-end;
			text-align: right;
			white-space: nowrap;
			overflow: hidden;
			text-overflow: ellipsis;
			color: $dim;
			font-family: Roboto Mono;
			font-size: 11px;
		}

		.devtools .section-link
		{
			flex-shrink: 0;
			font-family: Material Symbols Outlined;
			font-size: 16px;
			color: $faint;
			margin-right: -4px;
		}

		.devtools .section.link > .section-head
		{
			cursor: pointer;
		}

		.devtools .section.link > .section-head:hover
		{
			background-color: $hover;
		}

		.devtools .section.link > .section-head:hover .section-link
		{
			color: $bright;
		}

		.devtools .section-body
		{
			flex-direction: column;
			min-width: 0px;
		}

		.devtools .section-body.padded
		{
			padding: 6px 10px;
		}

		.devtools .section.collapsed > .section-body
		{
			display: none;
		}

		.devtools .section.collapsible > .section-head
		{
			cursor: pointer;
		}

		.devtools .section.collapsible > .section-head:hover
		{
			background-color: $hover;
		}

		.devtools .section-chevron
		{
			font-family: Material Symbols Outlined;
			font-size: 16px;
			color: $dim;
			margin-left: -4px;
		}

		//
		// Facts: label and value pairs in a grid of cells
		//

		.devtools .facts
		{
			display: grid;
			grid-template-columns: repeat(auto-fill, minmax(200px, 1fr));
			grid-auto-rows: 24px;
			min-width: 0px;
			border-bottom: 1px solid $line;
		}

		.devtools .fact
		{
			align-items: center;
			gap: 8px;
			min-width: 0px;
			padding: 0px 10px;
			border-right: 1px solid $line-soft;
			border-bottom: 1px solid $line-soft;
		}

		.devtools .fact-key
		{
			flex-shrink: 0;
			color: $dim;
		}

		.devtools .fact-value
		{
			flex-grow: 1;
			flex-shrink: 1;
			min-width: 0px;
			justify-content: flex-end;
			text-align: right;
			white-space: nowrap;
			overflow: hidden;
			text-overflow: ellipsis;
			font-family: Roboto Mono;
			color: $bright;
		}

		.devtools .fact-value.warning { color: $warn; }
		.devtools .fact-value.bad { color: $bad; }

		//
		// Tables: grid rows sharing one column definition, numbers right aligned in mono
		//

		.devtools .table
		{
			flex-direction: column;
			flex-shrink: 0;
			min-width: 0px;
		}

		.devtools .data-header, .devtools .data-row
		{
			display: grid;
			align-items: center;
			gap: 10px;
			min-width: 0px;
			padding: 0px 10px;
		}

		.devtools .data-header
		{
			height: 20px;
			color: $faint;
			font-size: 11px;
			border-bottom: 1px solid $line-soft;
		}

		.devtools .table.banded > .data-header
		{
			height: 24px;
			background-color: $band;
			color: $dim;
			font-size: 11px;
		}

		.devtools .table.banded > .data-header.link
		{
			cursor: pointer;
		}

		.devtools .table.banded > .data-header.link:hover
		{
			background-color: $hover;
		}

		.devtools .table.banded > .data-header > .cell.first
		{
			color: $text;
			font-size: 12px;
			font-weight: 600;
		}

		.devtools .data-row
		{
			height: 22px;
			border-bottom: 1px solid $line-soft;
		}

		.devtools .data-row.last
		{
			border-bottom: 0px solid transparent;
		}

		.devtools .data-row.link
		{
			cursor: pointer;
		}

		.devtools .data-row:hover
		{
			background-color: $hover;
		}

		.devtools .data-row.selected
		{
			background-color: $line;
		}

		.devtools .data-row.group
		{
			height: 20px;
			color: $faint;
			font-size: 11px;
			font-weight: 600;
		}

		.devtools .data-row.group > .cell
		{
			grid-column: 1 / -1;
		}

		.devtools .data-row.total
		{
			border-top: 1px solid $line;
		}

		.devtools .cell
		{
			min-width: 0px;
			align-items: center;
			white-space: nowrap;
			overflow: hidden;
			text-overflow: ellipsis;
		}

		.devtools .cell-text
		{
			min-width: 0px;
			flex-shrink: 1;
			white-space: nowrap;
			overflow: hidden;
			text-overflow: ellipsis;
		}

		.devtools .cell.number
		{
			justify-content: flex-end;
			text-align: right;
			font-family: Roboto Mono;
			color: $bright;
		}

		.devtools .data-header .cell.number { color: inherit; }

		.devtools .cell.note
		{
			color: $dim;
		}

		.devtools .cell.number.dim { color: $dim; }
		.devtools .cell.number.warning { color: $warn; }
		.devtools .cell.number.bad { color: $bad; }

		.devtools .cell.swatched
		{
			gap: 7px;
		}

		.devtools .swatch
		{
			flex-shrink: 0;
			width: 3px;
			height: 12px;
		}

		.devtools .cell-bar
		{
			flex-grow: 1;
			height: 6px;
			background-color: $line-soft;
		}

		.devtools .cell-bar-fill
		{
			height: 100%;
			background-color: #6e6e6e;
		}

		.devtools .cell.warning .cell-bar-fill { background-color: $warn; }
		.devtools .cell.bad .cell-bar-fill { background-color: $bad; }

		//
		// Alerts: one line each - what, the number, where to look
		//

		.devtools .findings
		{
			flex-direction: column;
			flex-shrink: 0;
			border-bottom: 1px solid $line;
		}

		.devtools .finding
		{
			display: grid;
			grid-template-columns: 3px 150px minmax(0, 1fr) auto;
			align-items: center;
			gap: 0px 10px;
			height: 24px;
			padding-right: 10px;
			border-bottom: 1px solid $line-soft;
		}

		.devtools .finding-mark
		{
			height: 100%;
			background-color: $warn;
		}

		.devtools .finding.bad .finding-mark { background-color: $bad; }
		.devtools .finding.info .finding-mark { background-color: $faint; }

		.devtools .finding-title
		{
			color: $warn;
			font-weight: 600;
			white-space: nowrap;
			overflow: hidden;
			text-overflow: ellipsis;
		}

		.devtools .finding.bad .finding-title { color: $bad; }
		.devtools .finding.info .finding-title { color: $text; }

		.devtools .finding-detail
		{
			color: $text;
			white-space: nowrap;
			overflow: hidden;
			text-overflow: ellipsis;
		}

		.devtools .finding-link
		{
			color: $faint;
			font-size: 11px;
		}

		.devtools .finding.link
		{
			cursor: pointer;
		}

		.devtools .finding.link:hover
		{
			background-color: $hover;
		}

		.devtools .finding.link:hover .finding-link
		{
			color: $bright;
		}

		.devtools .findings-more
		{
			height: 22px;
			align-items: center;
			padding: 0px 13px;
			color: $dim;
			cursor: pointer;
		}

		.devtools .findings-more:hover
		{
			color: $bright;
		}

		//
		// The frame chart
		//

		.devtools .chart
		{
			flex-direction: column;
			flex-shrink: 0;
			min-width: 0px;
			background-color: $plot;
		}

		.devtools .chart-plot
		{
			flex-shrink: 0;
			height: 130px;
		}

		.devtools .chart-legend
		{
			flex-shrink: 0;
			overflow: hidden;
			gap: 14px;
			height: 20px;
			align-items: center;
			padding: 0px 10px;
			color: $dim;
			font-size: 11px;
		}

		.devtools .legend-key
		{
			align-items: center;
			gap: 5px;
		}

		.devtools .legend-key .swatch
		{
			width: 8px;
			height: 8px;
		}

		.devtools .chart-legend .grow
		{
			flex-grow: 1;
		}

		.devtools .chart-legend .legend-note
		{
			font-family: Roboto Mono;
			color: $faint;
		}

		.devtools .histogram
		{
			flex-shrink: 0;
			height: 96px;
			background-color: $plot;
		}

		//
		// Hosted debug overlay drawers, and the device report
		//

		.devtools .overlay-view
		{
			flex-shrink: 0;
			overflow: hidden;
			margin: 6px 10px;
		}

		.devtools .device-lines
		{
			flex-direction: column;
			padding: 6px 10px;
			font-family: Roboto Mono;
			font-size: 11px;
			color: $dim;
			gap: 2px;
		}

		.devtools .hint
		{
			color: $faint;
			padding: 4px 10px;
		}

		.devtools.narrow .hide-narrow
		{
			display: none;
		}

		//
		// Network analyzer
		//

		.devtools .net-toolbar
		{
			flex-shrink: 0;
			align-items: center;
			gap: 6px;
			padding: 0px 6px;
			border-bottom: 1px solid $line-soft;
			height: 34px;
			background-color: $band;
		}

		.devtools .net-toolbar .grow
		{
			flex-grow: 1;
		}

		// Raised, so they read as buttons rather than as status icons
		.devtools .net-toolbar .icon-button
		{
			height: 24px;
			width: 30px;
			color: $text;
			background-color: #2e2e2e;
			border: 1px solid #484848;
			border-radius: 3px;
		}

		// A labelled button in the bar stands as tall as the icon ones beside it
		.devtools .net-toolbar .head-button
		{
			height: 24px;
			padding: 0px 10px;
			margin-left: 0px;
			align-items: center;
		}

		.devtools .net-toolbar .icon-button:hover
		{
			color: $bright;
			background-color: #3d3d3d;
			border: 1px solid #5e5e5e;
		}

		.devtools .net-toolbar .icon-button:active
		{
			background-color: #262626;
		}

		.devtools .net-toolbar .icon-button.active
		{
			color: $bright;
			background-color: #484848;
			border: 1px solid #6a6a6a;
		}

		.devtools .net-toolbar .icon-button.record.on, .devtools .net-toolbar .icon-button.record.on:hover
		{
			color: $bad;
		}

		// Raised like the buttons, with the one that's showing lit
		.devtools .segments
		{
			flex-shrink: 0;
			border: 1px solid #484848;
			border-radius: 3px;
			overflow: hidden;
		}

		.devtools .segment
		{
			height: 24px;
			padding: 0px 12px;
			align-items: center;
			color: $text;
			font-weight: 600;
			background-color: #2e2e2e;
			cursor: pointer;
			border-right: 1px solid #484848;
		}

		.devtools .segment:hover
		{
			color: $bright;
			background-color: #3d3d3d;
		}

		.devtools .segment.active
		{
			color: $bright;
			background-color: #5c5c5c;
		}

		.devtools .net-session
		{
			padding-left: 6px;
			color: $faint;
		}

		.devtools .net-session.live
		{
			color: $good;
		}

		.devtools .net-view
		{
			flex-direction: column;
			flex-grow: 1;
			flex-shrink: 1;
			min-height: 0px;
		}

		.devtools .net-view.scrolls
		{
			overflow-y: scroll;
		}

		// A scrolling column's sections keep their height and scroll, rather than squash
		.devtools .net-view.scrolls > *, .devtools .ui-details > *, .devtools .ui-tree-pane > *
		{
			flex-shrink: 0;
		}

		//
		// Network timeline
		//

		.devtools .nettl-bar
		{
			flex-shrink: 0;
			align-items: center;
			gap: 6px;
			padding: 4px 10px;
		}

		.devtools .nettl-filter
		{
			flex-grow: 1;
			flex-shrink: 1;
			min-width: 0px;
			height: 24px;
			background-color: $bg;
			border: 1px solid $line;
			font-family: Roboto Mono;
			font-size: 12px;
			color: $text;
			align-items: center;
			padding: 0px 6px;
		}

		.devtools .nettl-filter:focus
		{
			border: 1px solid $faint;
		}

		.devtools .nettl-select
		{
			flex-shrink: 0;
			align-items: center;
			gap: 4px;
			max-width: 280px;
			height: 24px;
			padding: 0px 4px 0px 8px;
			background-color: $bg;
			border: 1px solid $line;
			color: $text;
			cursor: pointer;
			overflow: hidden;
		}

		.devtools .nettl-select:hover
		{
			background-color: $hover;
		}

		.devtools .nettl-select-text
		{
			flex-shrink: 1;
			min-width: 0px;
			white-space: nowrap;
			overflow: hidden;
			text-overflow: ellipsis;
		}

		.devtools .nettl-select-icon
		{
			flex-shrink: 0;
			font-family: Material Symbols Outlined;
			font-size: 16px;
			color: $dim;
		}

		.devtools .nettl-page
		{
			flex-direction: column;
			flex-grow: 1;
			flex-shrink: 1;
			min-height: 0px;
		}

		.devtools .nettl-page > .facts
		{
			flex-shrink: 0;
		}

		.devtools .section.nettl-fill
		{
			flex-grow: 1;
			flex-shrink: 1;
			min-height: 0px;
		}

		.devtools .nettl-fill > .section-body
		{
			flex-grow: 1;
			min-height: 0px;
		}

		.devtools .nettl-split
		{
			flex-grow: 1;
			min-height: 0px;
		}

		.devtools .nettl-split > .split-left, .devtools .nettl-split > .split-right
		{
			flex-direction: column;
			flex-shrink: 1;
			min-height: 0px;
		}

		.devtools .section.nettl-dock
		{
			flex-grow: 1;
			min-height: 0px;
		}

		.devtools .nettl-dock > .section-body
		{
			flex-grow: 1;
			min-height: 0px;
			overflow: scroll;
		}

		.devtools .nettl-unpin
		{
			flex-shrink: 0;
			font-size: 13px;
			color: $faint;
		}

		.devtools .nettl-unpin:hover
		{
			color: $text;
		}

		.devtools .nettl-split.vertical > .splitter.nettl-grip
		{
			flex-shrink: 0;
			height: 12px;
			justify-content: center;
			align-items: center;
			cursor: row-resize;
			background-color: $plot;
			border-top: 1px solid $line;
		}

		.devtools .nettl-grip-bar
		{
			width: 48px;
			height: 3px;
			background-color: $faint;
		}

		.devtools .nettl-grip:hover .nettl-grip-bar, .devtools .nettl-split.dragging > .nettl-grip .nettl-grip-bar
		{
			background-color: $text;
		}

		.devtools .nettl-view
		{
			position: relative;
			flex-grow: 1;
			min-height: 0px;
			overflow-x: hidden;
			overflow-y: scroll;
			scrollbar-width: 10px;
			background-color: $plot;
			cursor: pointer;
		}

		.devtools .nettl-tooltip
		{
			position: absolute;
			flex-direction: column;
			gap: 2px;
			padding: 8px;
			background-color: #1c1c1c;
			border: 1px solid $line;
			font-family: Roboto Mono;
			font-size: 11px;
			font-weight: 500;
			color: $text;
			pointer-events: none;
			z-index: 10;
		}

		.devtools .nettl-tooltip > label.dim { color: $dim; }
		.devtools .nettl-tooltip > label.faint { color: $faint; }

		//
		// UI inspector: the panel tree beside what's picked - its box, the rules that matched, what it computed to
		//

		.devtools .ui-inspector
		{
			flex-grow: 1;
			flex-shrink: 1;
			min-height: 0px;
		}

		.devtools .ui-tree-pane
		{
			flex-direction: column;
			width: 42%;
			flex-shrink: 0;
			overflow-y: scroll;
			border-right: 1px solid $line;
		}

		.devtools .ui-tree-pane .data-row
		{
			height: 20px;
		}

		.devtools .ui-node
		{
			font-family: Roboto Mono;
			font-size: 11px;
			white-space: nowrap;
		}

		.devtools .ui-node.dim
		{
			color: $faint;
		}

		.devtools .ui-details
		{
			flex-direction: column;
			flex-grow: 1;
			flex-shrink: 1;
			min-width: 0px;
			overflow-y: scroll;
		}

		.devtools .ui-details > .quiet
		{
			padding: 12px;
		}

		.devtools .ui-head
		{
			flex-shrink: 0;
			flex-direction: column;
			padding: 8px 10px;
			background-color: $band;
			border-bottom: 1px solid $line-soft;
		}

		.devtools .ui-signature
		{
			font-family: Roboto Mono;
			color: $bright;
		}

		.devtools .ui-source
		{
			color: $dim;
			font-size: 11px;
		}

		.devtools .ui-filter
		{
			width: 140px;
			height: 20px;
			margin-left: 8px;
			padding: 0px 6px;
			align-items: center;
			background-color: $plot;
			border: 1px solid $line;
			color: $text;
			font-size: 11px;
		}

		.devtools .box-model
		{
			padding: 10px;
			justify-content: center;
			font-family: Roboto Mono;
			font-size: 11px;
		}

		.devtools .bm-layer
		{
			flex-direction: column;
			align-items: stretch;
			flex-grow: 1;
			max-width: 420px;
			border: 1px dashed $faint;
			padding: 0px 4px;
		}

		.devtools .bm-margin { background-color: #3a2f22; }
		.devtools .bm-border { background-color: #3b3622; border: 1px solid #8c7d45; }
		.devtools .bm-padding { background-color: #27331f; }

		.devtools .bm-row
		{
			justify-content: space-between;
		}

		.devtools .bm-name
		{
			width: 60px;
			color: $dim;
		}

		.devtools .bm-name-spacer
		{
			width: 60px;
		}

		.devtools .bm-edge
		{
			justify-content: center;
			color: $text;
			padding: 2px 0px;
		}

		.devtools .bm-edge.side
		{
			width: 34px;
			align-items: center;
		}

		.devtools .bm-middle
		{
			align-items: stretch;
		}

		.devtools .bm-inner
		{
			flex-grow: 1;
		}

		.devtools .bm-content
		{
			flex-grow: 1;
			justify-content: center;
			padding: 8px 4px;
			margin: 2px 0px;
			background-color: #263240;
			border: 1px solid #4a5a6a;
			color: $bright;
		}

		.devtools .ui-rule
		{
			flex-direction: column;
			flex-shrink: 0;
			padding: 4px 10px 6px 10px;
			border-bottom: 1px solid $line-soft;
			font-family: Roboto Mono;
			font-size: 11px;
		}

		.devtools .ui-rule-head
		{
			justify-content: space-between;
			gap: 10px;
			padding-bottom: 2px;
		}

		.devtools .ui-selector
		{
			color: $bright;
		}

		.devtools .ui-rule-source
		{
			color: $dim;
			flex-shrink: 0;
		}

		.devtools .ui-decl
		{
			padding-left: 14px;
			gap: 6px;
		}

		.devtools .ui-prop
		{
			color: #c2a46e;
		}

		.devtools .ui-value
		{
			color: $text;
		}

		.devtools .ui-decl.overridden .ui-prop, .devtools .ui-decl.overridden .ui-value
		{
			color: $faint;
			text-decoration: line-through;
		}

		.devtools .table .ui-prop, .devtools .table .ui-value
		{
			font-family: Roboto Mono;
			font-size: 11px;
		}

		//
		// Console
		//

		.devtools .console
		{
			flex-direction: column;
			flex-grow: 1;
			flex-shrink: 1;
			min-height: 0px;
			background-color: $plot;
		}

		.devtools .console-bar
		{
			flex-shrink: 0;
			height: 26px;
			align-items: stretch;
			background-color: $band;
			border-bottom: 1px solid $line-soft;
		}

		.devtools .console-filter, .devtools .console-input
		{
			background-color: $bg;
			border: 1px solid $line;
			font-family: Roboto Mono;
			font-size: 12px;
			color: $text;
			align-items: center;
			padding: 0px 6px;
		}

		.devtools .console-filter
		{
			flex-grow: 1;
			margin: 3px 4px;
		}

		.devtools .console-input
		{
			flex-shrink: 0;
			height: 26px;
			margin: 4px 6px 6px 6px;
		}

		.devtools .console-filter:focus, .devtools .console-input:focus
		{
			border: 1px solid $faint;
		}

		.devtools .console-output
		{
			flex-grow: 1;
			overflow-y: scroll;
			padding: 2px 10px;
			font-family: Roboto Mono;
			font-size: 12px;
		}

		.devtools .console-line
		{
			white-space: nowrap;
			height: 17px;
			color: $text;
		}

		.devtools .console-line.trace { color: $faint; }
		.devtools .console-line.warn { color: $warn; }
		.devtools .console-line.error { color: $bad; }

		// Last, and doubled up, so nothing that sets a display beats it. A block counts as the first of its selectors that
		// matches, so a hidden page that fills needs a block of its own to beat .page.fills
		.devtools .hidden, .devtools .hidden.page
		{
			display: none;
		}

		.devtools .page.fills.hidden
		{
			display: none;
		}

		//
		// Tooltips and the console's autocomplete aren't under .devtools: each opens in an OS window of its own
		//

		.tooltip
		{
			background-color: #202020;
			border: 1px solid $line;
			padding: 5px 8px;
			color: $text;
			font-family: Inter;
			font-size: 12px;
		}

		.tooltip.profiler-scope-tooltip { max-width: 480px; transition: none; }
		.tooltip.profiler-scope-tooltip:intro { opacity: 1; }
		.tooltip.profiler-scope-tooltip > label { white-space: pre-wrap; font-weight: normal; }

		.popup-panel.autocomplete
		{
			flex-direction: column;
			background-color: #202020;
			border: 1px solid $line;
			padding: 2px;
			font-family: Roboto Mono;
			font-size: 12px;
			color: $text;
		}

		.devtools .page.cpu-page { display: flex; flex-direction: column; }
		.devtools .page.profiler-page { display: flex; flex-direction: column; }
		.devtools .page.cpu-page.hidden, .devtools .page.profiler-page.hidden { display: none; }
		.devtools .cpu-facts { grid-template-columns: repeat(auto-fit, minmax(270px, 1fr)); grid-auto-rows: 30px; flex-shrink: 0; }
		.devtools .profiler-toolbar
		{
			flex-wrap: wrap;
			align-items: center;
			gap: 4px;
			padding: 5px 8px;
			flex-shrink: 0;
			background-color: $band;
		}
		.devtools .profiler-search
		{
			width: 240px;
			min-width: 120px;
			background-color: $plot;
			padding: 5px 8px;
			font-size: 12px;
			color: $text;
			border: 1px solid $line;
		}
		.devtools .profiler-details
		{
			padding: 5px 10px;
			font-size: 11px;
			color: $dim;
			white-space: pre-wrap;
			flex-shrink: 0;
		}
		.devtools .profiler-lanes
		{
			flex-direction: column;
			max-height: 360px;
			overflow-y: scroll;
			flex-shrink: 0;
			background-color: $plot;
		}
		.devtools .profiler-inspector
		{
			flex-direction: column;
		}
		.devtools .profiler-detail-columns { display: grid; grid-template-columns: minmax(0, 2fr) minmax(300px, 1fr); gap: 0px; align-items: start; }
		.devtools.narrow .profiler-detail-columns { grid-template-columns: minmax(0, 1fr); }
		.devtools .profiler-statistics { flex-direction: column; min-width: 0px; border-left: 1px solid $line; }
		.devtools.narrow .profiler-statistics { border-left: 0px; border-top: 1px solid $line; }
		.devtools .profiler-inspector .cell-marker { width: 14px; flex-shrink: 0; text-align: center; }
		.devtools .profiler-timeline-divider { height: 6px; flex-shrink: 0; cursor: ns-resize; background-color: $line; }
		.devtools .profiler-timeline-divider:hover, .devtools .profiler-timeline-divider.dragging { background-color: $faint; }
		.devtools .profiler-time-ruler { flex-shrink: 0; overflow: hidden; background-color: $plot; }
		.devtools .profiler-timeline { margin: 0px; }
		.devtools .profiler-frame-overview { margin: 6px 0px; }
		.devtools .profiler-analysis-title { font-size: 12px; color: $text; padding-right: 8px; }
		.devtools .profiler-scope-heading { align-items: center; flex-wrap: wrap; background-color: $band; }
		.devtools .profiler-scope-heading .profiler-details { flex-grow: 1; flex-shrink: 1; min-width: 0px; color: $text; }
		.devtools .profiler-distribution-controls { margin-left: auto; }
		.devtools .profiler-capture-button.active { background-color: #38414c; color: $bright; }
		.devtools .profiler-distribution { display: flex; flex-direction: column; padding: 0px 8px; }
		.devtools .profiler-distribution-facts { height: 36px; grid-template-columns: repeat(4, minmax(0, 1fr)); grid-template-rows: minmax(0, 1fr); border-bottom: 0px; }
		.devtools .profiler-distribution-facts .fact { flex-direction: column; align-items: stretch; justify-content: center; gap: 2px; padding: 2px 8px; }
		.devtools .profiler-distribution-facts .fact-key { font-size: 10px; }
		.devtools .profiler-distribution-facts .fact-value { width: 100%; flex-grow: 0; flex-shrink: 0; justify-content: flex-start; text-align: left; }
		.devtools .profiler-inspector .hidden, .devtools .profiler-memory .hidden { display: none; }
		.devtools .profiler-inspector .cell-text { flex-grow: 1; }
		.devtools .profiler-inspector-column { flex-direction: column; min-width: 0px; }
		.devtools .profiler-instance-scroll { flex-direction: column; max-height: 140px; overflow-y: scroll; }
		.devtools .profiler-tree-scroll { flex-direction: column; max-height: 420px; overflow-y: scroll; }
		.devtools .profiler-memory { flex-direction: column; flex-shrink: 0; }
		.devtools .profiler-memory > .hint { padding: 6px 10px; }
		.devtools .profiler-memory-tables { display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, 1fr); flex-shrink: 0; }
		.devtools .profiler-memory-types { border-left: 1px solid $line; }
		.devtools.narrow .profiler-memory-tables { grid-template-columns: minmax(0, 1fr); }
		.devtools.narrow .profiler-memory-types { display: none; }
		.devtools .profiler-memory .data-row.selected { background-color: #38414c; }
		.devtools .profiler-memory .data-row.group { color: $dim; cursor: pointer; }
		.devtools .profiler-memory .data-row.group:hover { color: $bright; }
		.devtools .profiler-network { flex-direction: column; flex-shrink: 0; }
		.devtools .profiler-network .hidden { display: none; }
		.devtools .profiler-network > .hint { padding: 6px 10px; }
		.devtools .profiler-network-tables { display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, 1fr); flex-shrink: 0; }
		.devtools .profiler-network-sent { border-left: 1px solid $line; }
		.devtools.narrow .profiler-network-tables { grid-template-columns: minmax(0, 1fr); }
		.devtools .profiler-network .data-row.group { color: $dim; cursor: pointer; }
		.devtools .profiler-network .data-row.group:hover { color: $bright; }
		.devtools .profiler-histogram { width: 100%; min-width: 0px; flex-shrink: 1; background-color: $plot; }
		.devtools .profiler-inspector .data-row.selected { background-color: #38414c; }

		.profiler-stream-option { flex-direction: row; align-items: center; gap: 5px; padding: 2px 6px; cursor: pointer; }
		.profiler-stream-option .checkmark { font-family: Material Icons; font-size: 13px; width: 16px; height: 16px; border: 1px solid #666; color: transparent; }
		.profiler-stream-option.checked .checkmark { color: #ddd; background-color: #38414c; }
		.profiler-stream-option.disabled { pointer-events: none; opacity: 0.4; }

		.profiler-capture-button
		{
			padding: 3px 8px;
			margin-left: 6px;
			background-color: #303030;
			border-radius: 3px;
			color: $text;
			font-size: 11px;
			cursor: pointer;
			flex-shrink: 0;
			&:hover { background-color: #414141; }
			&.disabled { opacity: 0.35; cursor: default; }
			&.disabled:hover { background-color: #303030; }
		}

		.popup-panel.autocomplete .button
		{
			padding: 3px 8px;
			cursor: pointer;
		}

		.popup-panel.autocomplete .button:hover, .popup-panel.autocomplete .button.active
		{
			background-color: #333333;
		}
		""";
}
