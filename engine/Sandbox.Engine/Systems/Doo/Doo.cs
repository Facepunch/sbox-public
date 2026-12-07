namespace Sandbox;

/// <summary>
/// A script stored on an event property.
/// </summary>
[Expose]
public partial class Doo
{
	/// <summary>
	/// The script to run when the event fires.
	/// </summary>
	public string Source { get; set; }

	private ScriptReceiverSource receiverSource;

	internal ScriptReceiverSource GetReceiverSource()
	{
		if ( receiverSource?.Original != Source ) receiverSource = new ScriptReceiverSource( Source );
		return receiverSource;
	}

	internal List<Variant> References { get; set; }

	/// <summary>
	/// Scene references assigned to this particular event.
	/// </summary>
	public IReadOnlyList<SceneInput> Inputs { get; init; } = [];

	/// <summary>
	/// Whether this script uses the bindings supplied to converted block events.
	/// </summary>
	public bool UsesLegacyEvent { get; internal set; }

	/// <summary>
	/// Copies the event with edited source, keeping any object references from a converted script.
	/// </summary>
	public Doo WithSource( string source ) => WithSource( source, Inputs );

	/// <summary>
	/// Copies the event with edited source and scene references.
	/// </summary>
	public Doo WithSource( string source, IReadOnlyList<SceneInput> inputs ) => new() { Source = source, Inputs = inputs.ToArray(), References = References, UsesLegacyEvent = UsesLegacyEvent };

	/// <summary>
	/// The top-level list of blocks that make up this task.
	/// </summary>
	public List<Block> Body { get; set; } = [];

	/// <summary>
	/// Determines how an invoke block resolves its target method.
	/// </summary>
	[Expose]
	public enum InvokeType : byte
	{
		[Icon( "public" )]
		[Title( "Static Global" )]
		Static,

		[Icon( "inventory" )]
		[Title( "Component" )]
		Member,
	}

	/// <summary>
	/// Returns a short display label describing this Doo's contents.
	/// </summary>
	public string GetLabel()
	{
		if ( IsEmpty() ) return "Empty";
		if ( Source is not null ) return "Script";

		return $"{Body.Count} Commands";
	}

	/// <summary>
	/// Returns true if this Doo has no blocks.
	/// </summary>
	public bool IsEmpty()
	{
		return Source is not null ? string.IsNullOrWhiteSpace( Source ) : Body == null || Body.Count == 0;
	}


	internal interface IHost
	{
		public void OnStarted( RunContext ctx );
		public void OnStopped( RunContext ctx );
	}
}
