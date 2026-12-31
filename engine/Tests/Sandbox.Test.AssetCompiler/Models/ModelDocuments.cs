using System.Globalization;
using System.Runtime.ExceptionServices;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Models;

namespace TestAssetCompiler;

/// <summary>Makes the key values of models from documents written here.</summary>
static class ModelDocuments
{
	const string Header = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc30:version{8c2d7a91-9c42-4bf0-883a-5a3b1762d4f1} -->\n";

	/// <summary>A root 10 up, with an arm on it that faces left, and a hand on that.</summary>
	public static readonly string Bones = Node( "Skeleton", "", Bone( "root", "0, 0, 10", "0, 0, 0", Bone( "arm", "10, 0, 0", "0, 90, 0", Bone( "hand", "5, 0, 0", "0, 0, 0" ) ) ) );

	public static string Bone( string name, string origin, string angles, params string[] children ) => Node( "Bone", $"name = \"{name}\"\norigin = [ {origin} ]\nangles = [ {angles} ]", children );

	public static string Node( string kind, string members = "", params string[] children ) => $"{{\n_class = \"{kind}\"\n{members}\nchildren = [ {string.Join( ", ", children )} ]\n}}";

	public sealed record Result( Kv3Value Keys, string Text, byte[] Compiled, List<string> Errors, List<string> Warnings )
	{
		/// <summary>One of its keys, in short.</summary>
		public string this[string name] => Show( Keys.Get( name ) );
	}

	/// <summary>A whole document's text.</summary>
	/// <param name="members">What the document itself has.</param>
	public static string Document( string[] lists, string members = "" ) => $"{Header}{{\nrootNode = {Node( "RootNode", members, lists )}\n}}";

	/// <summary>Compiles a document as models are, and everything it's made of.</summary>
	public static CompileSession Build( params string[] lists )
	{
		using var content = new TestContent();
		return content.Compile( content.Write( "a.vmdl", Document( lists ) ) );
	}

	/// <param name="look">Given the model after its modifiers.</param>
	/// <param name="meta">What its .meta file has.</param>
	/// <param name="members">What the document itself has.</param>
	/// <param name="files">Other files there are.</param>
	public static Result Compile( string[] lists, GameDataClass[] classes = null, Action<ModelContents> look = null, string meta = null, string members = "", params (string Path, string Text)[] files )
	{
		using var content = new TestContent();
		var path = content.Write( "a.vmdl", Document( lists, members ) );
		if ( meta is not null ) content.Write( "a.vmdl.meta", meta );
		foreach ( var file in files ) content.Write( file.Path, file.Text );

		string text = null;
		ExceptionDispatchInfo failure = null;
		var compiler = new KeysOnly( model =>
		{
			try
			{
				look?.Invoke( model );
			}
			catch ( Exception exception )
			{
				// A compile would only report it
				failure = ExceptionDispatchInfo.Capture( exception );
			}
			text = ModelKeyValues.Text( model );
		} );
		var session = new CompileSession( new CompileOptions { Mounts = content.Mounts, Host = new Host( classes ?? [] ), Compilers = new CompilerSet( [compiler] ) } );
		session.Compile( path );
		failure?.Throw();
		return new( string.IsNullOrEmpty( text ) ? null : Kv3TextSerializer.Parse( text ).Root, text, session.Failed ? null : session.Outputs[^1].Data,
			Said( CompileSeverity.Error ), Said( CompileSeverity.Warning ) );

		List<string> Said( CompileSeverity severity ) => [.. session.Messages.Where( x => x.Severity == severity ).Select( x => $"{x.Node}: {x.Text}" )];
	}

	/// <summary>A value on one line, with numbers rounded to what matters.</summary>
	public static string Show( Kv3Value value )
	{
		var plain = value?.Untyped();
		return plain switch
		{
			null => "nothing",
			Kv3NullValue => "null",
			Kv3ObjectValue all => $"{{{string.Join( " ", all.Members.Select( x => $"{x.Name}={Show( x.Value )}" ) )}}}",
			Kv3ArrayValue list => $"[{string.Join( " ", list.Values.Select( Show ) )}]",
			Kv3StringValue text => ReferenceEquals( value, plain ) ? $"'{text.Value}'" : $"resource:'{text.Value}'",
			Kv3BooleanValue flag => flag.Value ? "true" : "false",
			_ => (Math.Round( plain.AsDouble(), 3 ) + 0.0).ToString( "0.###", CultureInfo.InvariantCulture ),
		};
	}

	sealed class KeysOnly( Action<ModelContents> then ) : TypeCompiler
	{
		public override string Identifier => "TestModel";
		public override string Extension => "vmdl";
		public override IReadOnlyList<(string, uint)> Versions => [("Test", 1)];

		public override void Compile( CompileContext context )
		{
			var model = new ModelContents( context, ModelDocument.Load( context, context.ReadSourceText() ) );
			new ModelFiles( model ).Load();
			ModelModifiers.Apply( model );
			then( model );
			context.WriteData( new Kv3ObjectValue() );
		}
	}

	sealed class Host( GameDataClass[] classes ) : ICompileHost
	{
		public GameDataClass FindGameData( string name ) => classes.FirstOrDefault( x => x.Name == name );
		public TypeCompiler Find( string extension ) => null;
		public bool Compile( CompileContext context ) => false;
		public uint? Fingerprint( string compiler, string name, uint data ) => null;
	}
}
