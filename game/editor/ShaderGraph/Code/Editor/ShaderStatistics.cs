using System;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

/// <summary>Source counts before optimization. A sample site in a shared function is counted once.</summary>
public sealed record ShaderStatistics( int Locals, int Textures, int ImageSamples, int Samplers,
	int Parameters, int StaticSwitches, double GenerationMs, double? CompileMs = null )
{
	/// <summary>Upper bound for independent Boolean specializations in one pixel pass.</summary>
	public long SwitchCombinations => 1L << StaticSwitches;
}

public sealed partial class ShaderGraphWindow
{
	private UI.Button statistics;

	// Only request the full material on demand. Never trigger another compile during normal editing.
	private async void ShowStatistics()
	{
		if ( Current is not {} page || statistics.Disabled ) return;
		statistics.Disabled = true;
		var version = page.Document.History.Version;
		try
		{
			var check = new GraphCheck( page.FilePath, projectOnly: false );
			var shader = await System.Threading.Tasks.Task.Run( () => check.Generate( compile: true ) );
			if ( !page.IsOpen || Current != page || closing ) return;
			if ( version != page.Document.History.Version || check.Statistics == null )
			{
				status.ShowMessage( check.HasErrors ? check.Validate()[0].Message : "Graph changed. Check statistics again." );
				return;
			}

			var stats = check.Statistics;
			var popup = new GraphPopup( statistics, 302, alignRight: true, embedded: true );
			popup.Style.Padding = 12;
			popup.Style.PaddingTop = 0;
			var form = popup.AddChild<UI.Form>();
			form.AddHeader( page.IsFunction ? "Function preview" : "Generated shader", "bar_chart" );
			Row( "Image samples", stats.ImageSamples, "Material image sample sites across shader stages. Triplanar counts three. Scene buffers are excluded." );
			Row( "Image bindings", stats.Textures, "Distinct material images. Several samples can share one binding." );
			Row( "Samplers", stats.Samplers, "Unique filtering and addressing combinations." );
			Row( "Parameters", stats.Parameters, "Reachable numeric and switch declarations, including render attributes." );
			Row( "Static switches", stats.StaticSwitches, "Material switches specialized per pixel pipeline." );
			Row( "Switch combinations", stats.SwitchCombinations.ToString( "N0" ), "Maximum combinations per pixel pass if all static switches vary independently. Only used combinations require pipelines." );
			Row( "Locals", stats.Locals, "Expressions assigned to local variables before optimization. GPU instruction counts vary." );
			Row( "Generation", $"{stats.GenerationMs:0.###} ms", "Generate and hash the shader source on a worker." );
			var timing = Row( "Borealis", "Compiling...", "Time waiting for the compiler, including queue and cache lookup. Excludes image loading." );
			var issues = await check.CompileAsync( shader );
			if ( !popup.IsValid ) return;
			if ( !page.IsOpen || Current != page || version != page.Document.History.Version ) { popup.Delete(); return; }
			timing.Text = check.HasErrors ? "Failed" : $"{check.Statistics.CompileMs:0.##} ms";
			if ( check.HasErrors ) timing.Tooltip = issues[0].Message;

			UI.Label Row( string label, object value, string help )
			{
				var result = new UI.Label { Text = value.ToString(), Tooltip = help };
				result.Style.MarginLeft = Sandbox.UI.Length.Auto;
				form.AddRow( label, result );
				return result;
			}
		}
		catch ( Exception e ) { if ( !closing && Current == page ) status.ShowMessage( e.Message ); }
		finally { if ( !closing && IsValid ) statistics.Disabled = false; }
	}
}
