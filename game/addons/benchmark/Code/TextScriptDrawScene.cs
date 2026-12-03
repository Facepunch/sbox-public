using System;

/// <summary>
/// Worst-case UI text rasterization: a unique 20-line page of screenplay every frame so the
/// text renderer cannot reuse baked string textures. Pages through The Dark Knight Rises
/// (OCR text from archive.org) and wraps when it runs out.
/// </summary>
public sealed class TextScriptDrawScene : Component, IBenchmarkComponent
{
	/// <summary>
	/// DjVuTXT derivative of https://archive.org/details/TheDarkKnightRisesScriptByJonathanNolanAndChristopherNolan
	/// </summary>
	public const string DefaultScriptUrl =
		"https://archive.org/download/TheDarkKnightRisesScriptByJonathanNolanAndChristopherNolan/The%20Dark%20Knight%20Rises%20Script%20by%20Jonathan%20Nolan%20and%20Christopher%20Nolan_djvu.txt";

	[Property] public string TestName { get; set; } = "rendering.ui.text";
	[Property] public float Duration { get; set; } = 10f;
	[Property] public string ScriptUrl { get; set; } = DefaultScriptUrl;
	[Property] public int LinesPerFrame { get; set; } = 20;

	string[] _lines;
	string[] _visible = Array.Empty<string>();
	int _offset;
	int _pageStart;
	bool _ready;
	bool _loading;

	public bool IsLoaded => _ready;
	public int LineOffset => _pageStart;
	public int LineCount => _lines?.Length ?? 0;
	public string[] VisibleLines => _visible;

	public string Header => !_ready
		? "Loading script…"
		: $"The Dark Knight Rises  ·  {_pageStart + 1} / {LineCount}";

	string IBenchmarkComponent.Name => TestName;
	float IBenchmarkComponent.Duration => Duration;

	// Public (not explicit-interface) so the runner can't miss this and fall through to the
	// interface default of `true`, which would start sampling on the "Loading script…" frame.
	public bool IsReady() => _ready && _lines is { Length: > 0 };

	protected override void OnStart()
	{
		EnsureVisibleBuffer();
		if ( !_ready && !_loading )
			_ = LoadScript();
	}

	protected override void OnEnabled()
	{
		if ( !Scene.GetAllComponents<BenchmarkRunner>().Any() )
			((IBenchmarkComponent)this).Start();
	}

	protected override void OnUpdate()
	{
		if ( !_ready || _lines is null || _lines.Length == 0 )
			return;

		FillPage();
		AdvanceOffset();
	}

	void IBenchmarkComponent.Start()
	{
		_offset = 0;

		if ( _lines is { Length: > 0 } )
		{
			FillPage();
			_ready = true;
			return;
		}

		// Keep the runner in WaitUntilReady until the fetch (or fallback) has produced a page.
		_ready = false;
		if ( !_loading )
			_ = LoadScript();
	}

	async Task LoadScript()
	{
		_loading = true;
		_ready = false;

		string text = null;
		try
		{
			var url = string.IsNullOrWhiteSpace( ScriptUrl ) ? DefaultScriptUrl : ScriptUrl;
			text = await Http.RequestStringAsync( url );
		}
		catch ( Exception e )
		{
			Log.Warning( $"TextScriptDrawScene: fetch failed ({e.Message}), using fallback text." );
		}

		_lines = ParseLines( text );
		_offset = 0;
		FillPage();
		AdvanceOffset();
		_loading = false;
		_ready = true;

		Log.Info( $"TextScriptDrawScene: {_lines.Length} lines, {LinesPerFrame} per frame." );
	}

	void FillPage()
	{
		if ( _lines is null || _lines.Length == 0 )
			return;

		EnsureVisibleBuffer();

		var n = _visible.Length;
		_pageStart = _offset;
		for ( int i = 0; i < n; i++ )
			_visible[i] = _lines[(_offset + i) % _lines.Length];
	}

	void AdvanceOffset()
	{
		if ( _lines is null || _lines.Length == 0 || _visible.Length == 0 )
			return;

		_offset = (_offset + _visible.Length) % _lines.Length;
	}

	void EnsureVisibleBuffer()
	{
		var n = Math.Max( 1, LinesPerFrame );
		if ( _visible.Length == n )
			return;

		_visible = new string[n];
		for ( int i = 0; i < n; i++ )
			_visible[i] = "";
	}

	static string[] ParseLines( string text )
	{
		if ( string.IsNullOrWhiteSpace( text ) || text.Length < 512 )
			return CreateFallbackLines();

		var parsed = text
			.Replace( "\r\n", "\n" )
			.Replace( '\r', '\n' )
			.Replace( '\f', '\n' )
			.Split( '\n' )
			.Select( l => l.TrimEnd() )
			.Where( l => l.Length > 0 )
			.ToArray();

		return parsed.Length >= 20 ? parsed : CreateFallbackLines();
	}

	static string[] CreateFallbackLines()
	{
		var lines = new string[1000];
		for ( int i = 0; i < lines.Length; i++ )
			lines[i] = $"[{i:D4}] THE DARK KNIGHT RISES  fallback line {i} — unique raster {i * 7919}  {new string( (char)('A' + (i % 26)), 8 )}";
		return lines;
	}
}
