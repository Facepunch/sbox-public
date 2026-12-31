using System.Text;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Resources;

namespace TestAssetCompiler;

/// <summary>Compiling to disk only what's out of date, and what a content build is told about it.</summary>
[TestClass]
public class BuildTest
{
	/// <summary>Reads the assets its lines name ("read x.probe"), files ("file x.txt") and makes others ("child x.kid").</summary>
	sealed class Lines : TypeCompiler
	{
		public uint Version = 1;
		public readonly List<string> Compiled = [];

		public override string Identifier => "CompileProbe";
		public override string Extension => "probe";
		public override IReadOnlyList<string> SourceExtensions => ["alt"];
		public override IReadOnlyList<(string, uint)> Versions => [("Probe Version", Version)];

		public override void Compile( CompileContext context )
		{
			foreach ( var line in context.ReadSourceText().Split( '\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) )
			{
				if ( line.Split( ' ' ) is not [var verb, var path] ) continue;
				if ( verb == "read" && context.ReadCompiled( path ) is null && !context.Describing ) context.Error( $"{path} isn't built" );
				if ( verb == "file" ) context.ReadInput( path, optional: true );
				if ( verb == "child" && !context.Describing ) context.CompileChild( path, Encoding.UTF8.GetBytes( "made" ) );
				if ( verb == "share" ) context.ShareChild( path, Encoding.UTF8.GetBytes( "shared" ) );
			}
			context.Argument( "quality", 3 );
			if ( context.Describing ) return;
			context.Data.Write( context.ReadSource() );
			lock ( Compiled ) Compiled.Add( context.ResourceName );
		}
	}

	sealed class Kid : TypeCompiler
	{
		public override string Identifier => "CompileKid";
		public override string Extension => "kid";
		public override IReadOnlyList<(string, uint)> Versions => [("Kid Version", 1)];
		public int Compiled;
		public bool Broken;

		public override void Compile( CompileContext context )
		{
			Compiled++;
			if ( Broken ) context.Error( "Broken" );
			context.ReadInput( "kid.txt", optional: true );
			context.Data.Write( context.ReadSource() );
		}
	}

	readonly TestContent content = new();
	readonly Lines compiler = new();
	readonly Kid kid = new();

	[TestCleanup]
	public void Cleanup() => content.Dispose();

	CompileOptions Options => new() { Mounts = content.Mounts, Compilers = new CompilerSet( [compiler, kid] ) };

	(BuildOutcome Outcome, string Compiled) Build( string path, CompileOptions options = null, bool force = false )
	{
		compiler.Compiled.Clear();
		var builder = new AssetBuilder( options ?? Options );
		var outcome = builder.Build( path, force: force );
		if ( outcome != BuildOutcome.Failed ) Assert.AreEqual( 0, builder.Messages.Count, string.Join( "\n", builder.Messages ) );
		return (outcome, string.Join( " ", compiler.Compiled ));
	}

	[TestMethod]
	public void CompilesOnlyWhatChanged()
	{
		content.Write( "a.probe", "read b.probe\nfile late.txt" );
		content.Write( "b.probe", "read c.probe" );
		content.Write( "c.probe", "file note.txt" );
		content.Write( "note.txt", "1" );

		Assert.AreEqual( (BuildOutcome.Compiled, "c.probe b.probe a.probe"), Build( "a.probe" ) );
		Assert.AreEqual( (BuildOutcome.Current, ""), Build( "a.probe" ) );
		Assert.AreEqual( (BuildOutcome.Compiled, "a.probe"), Build( "a.probe", force: true ) );

		content.Write( "late.txt", "now it's here" );
		Assert.AreEqual( (BuildOutcome.Compiled, "a.probe"), Build( "a.probe" ) );

		// c is what changed, and b has c's new checksum in it, so a sees a new b
		content.Write( "note.txt", "2" );
		Assert.AreEqual( (BuildOutcome.Compiled, "c.probe b.probe a.probe"), Build( "a.probe" ) );

		var faster = Options with { Arguments = new Dictionary<string, string> { ["quality"] = "1" } };
		Assert.AreEqual( (BuildOutcome.Compiled, "c.probe b.probe a.probe"), Build( "a.probe", faster ) );
		Assert.AreEqual( (BuildOutcome.Current, ""), Build( "a.probe", faster ) );

		compiler.Version++;
		Assert.AreEqual( BuildOutcome.Compiled, Build( "a.probe", faster ).Outcome );
	}

	[TestMethod]
	public void AssetsCanReadEachOther()
	{
		content.Write( "a.probe", "read b.probe" );
		content.Write( "b.probe", "read a.probe" );
		Assert.AreEqual( BuildOutcome.Failed, new AssetBuilder( Options ).Build( "a.probe" ), "Neither can be first" );

		content.Write( "b.probe", "" );
		Assert.AreEqual( BuildOutcome.Compiled, Build( "a.probe" ).Outcome );
		content.Write( "b.probe", "read a.probe" );
		var builder = new AssetBuilder( Options );
		Assert.AreEqual( BuildOutcome.Compiled, builder.Build( "a.probe" ) );
		Assert.AreEqual( (CompileSeverity.Warning, "b.probe and a.probe read each other's compiled output"), builder.Messages.Select( x => (x.Severity, x.Text) ).Distinct().Single() );
	}

	[TestMethod]
	public void FailsWithWhatItReads()
	{
		content.Write( "a.probe", "read b.probe" );
		content.Write( "b.probe", "file b.txt" );
		Assert.AreEqual( BuildOutcome.Compiled, Build( "a.probe" ).Outcome );
		var before = File.ReadAllBytes( content.FullPath( "a.probe_c" ) );

		// b still has the file it compiled to before, which a could read
		content.Write( "b.probe", "read missing.probe" );
		content.Write( "a.probe", "read b.probe\n" );
		var builder = new AssetBuilder( Options );
		Assert.AreEqual( BuildOutcome.Failed, builder.Build( "a.probe" ) );
		Assert.AreEqual( "b.probe, which it reads, failed to compile", builder.Messages[^1].Text );
		CollectionAssert.AreEqual( before, File.ReadAllBytes( content.FullPath( "a.probe_c" ) ) );
	}

	[TestMethod]
	public void NothingIsCompiledInAReadOnlyFolder()
	{
		content.Write( "shared.probe", "", "core" );
		content.Write( "a.probe", "read shared.probe" );
		var mounts = new ContentMounts( content.Mounts.Mounts.Select( x => x with { IsReadOnly = x.Mod == "core" } ) );
		var readOnly = Options with { Mounts = mounts };
		Assert.AreEqual( BuildOutcome.Failed, new AssetBuilder( readOnly ).Build( "a.probe" ), "It was never compiled" );
		Assert.IsFalse( File.Exists( content.FullPath( "shared.probe_c", "core" ) ) );

		// A compiled file that came with it is used, whatever its source says now
		Assert.AreEqual( BuildOutcome.Compiled, Build( "shared.probe" ).Outcome );
		content.Write( "shared.probe", "changed", "core" );
		Assert.AreEqual( (BuildOutcome.Compiled, "a.probe"), Build( "a.probe", readOnly ) );
	}

	[TestMethod]
	public void WritesEverythingOrNothing()
	{
		content.Write( "a.probe", "child a.kid\nchild new.kid" );
		content.Write( "kid.txt", "1" );
		content.Write( "a.kid_c", "from before" );

		// A folder in the way of the last one
		var parent = Directory.CreateDirectory( content.FullPath( "a.probe_c" ) );
		var builder = new AssetBuilder( Options );
		Assert.AreEqual( BuildOutcome.Failed, builder.Build( "a.probe", force: true ) );
		Assert.AreEqual( CompileSeverity.Error, builder.Messages.Single().Severity );
		Assert.AreEqual( 0, builder.Written.Count );
		Assert.AreEqual( "from before", File.ReadAllText( content.FullPath( "a.kid_c" ) ) );
		Assert.IsFalse( File.Exists( content.FullPath( "new.kid_c" ) ) );

		parent.Delete();
		builder = new AssetBuilder( Options );
		Assert.AreEqual( BuildOutcome.Compiled, builder.Build( "a.probe", force: true ) );
		Assert.AreEqual( 3, builder.Written.Count );
	}

	[TestMethod]
	public void FindsFilesSpelledAsTheDiskDoes()
	{
		// As a disk that tells names apart by case would have them
		string[] onDisk = ["/Models/A.probe", "/Models/a.PROBE_c", "/Models/"];
		string Spell( string path )
		{
			foreach ( var name in onDisk ) path = path.Replace( name, name, StringComparison.OrdinalIgnoreCase );
			return path;
		}
		content.Write( "Models/A.probe", "" );
		var mounts = new ContentMounts( content.Mounts.Mounts, Spell );
		Assert.AreEqual( "Models/A.probe", mounts.Find( "models/a.probe" ).RelativePath );
		Assert.AreEqual( "Models/new.probe", mounts.Locate( "models/new.probe", "game" ).RelativePath );

		// The file it compiled to before is the one written
		var builder = new AssetBuilder( Options with { Mounts = mounts } );
		Assert.AreEqual( BuildOutcome.Compiled, builder.Build( "models/a.probe" ) );
		StringAssert.EndsWith( builder.Written.Single(), "/Models/a.PROBE_c" );
		StringAssert.EndsWith( CurrentCheck.OutputPath( Options with { Mounts = mounts }, mounts.Find( "models/a.probe" ), compiler ), "/Models/a.PROBE_c" );
	}

	[TestMethod]
	public void FilesTheGameReadsAreKeptApart()
	{
		var file = new TestRelated();
		content.Write( "maps/a.related", "" );
		var session = content.Compile( "maps/a.related", null, file );
		var info = CompiledInfo.Read( session.Outputs[^1].Data ).Info;
		CollectionAssert.AreEqual( new[] { "maps/a.navdata" }, info.RelatedFiles( ofGame: true ).ToArray() );
		CollectionAssert.AreEqual( new[] { "maps/a.max" }, info.RelatedFiles( ofGame: false ).ToArray() );
	}

	sealed class TestRelated : TypeCompiler
	{
		public override string Identifier => "CompileRelated";
		public override string Extension => "related";
		public override IReadOnlyList<(string, uint)> Versions => [("Related Version", 1)];

		public override void Compile( CompileContext context )
		{
			context.AddRelatedGameFile( "maps/a.navdata" );
			context.AddRelated( "maps/a.max" );
			context.Data.Write( context.ReadSource() );
		}
	}

	[TestMethod]
	public void FirstOfSeveralSourcesWins()
	{
		content.Write( "a.alt", "" );
		Assert.AreEqual( (BuildOutcome.Compiled, "a.probe"), Build( "a.alt" ) );

		content.Write( "a.probe", "" );
		Assert.IsFalse( CurrentCheck.Check( Options, "a.alt" ).Current, "Another source makes it now" );
		Assert.AreEqual( (BuildOutcome.Current, ""), Build( "a.alt" ) );
		Assert.AreEqual( (BuildOutcome.Compiled, "a.probe"), Build( "a.probe" ) );
	}

	[TestMethod]
	public void FindsChildrenThatAreGone()
	{
		content.Write( "a.probe", "child made/one.kid" );
		Assert.AreEqual( BuildOutcome.Compiled, Build( "a.probe" ).Outcome );
		Assert.AreEqual( BuildOutcome.Current, Build( "a.probe" ).Outcome );
		File.Delete( content.FullPath( "made/one.kid_c" ) );
		Assert.AreEqual( BuildOutcome.Compiled, Build( "a.probe" ).Outcome );
		Assert.IsTrue( File.Exists( content.FullPath( "made/one.kid_c" ) ) );
	}

	[TestMethod]
	public void KeepsChildrenThatAreCurrent()
	{
		content.Write( "a.probe", "child made/one.kid" );
		var keeping = Options with { KeepCurrentChildren = true };
		Build( "a.probe", keeping );
		var compiled = CompiledInfo.Read( content.FullPath( "a.probe_c" ) ).Info;

		Build( "a.probe", keeping, force: true );
		Assert.AreEqual( 1, kid.Compiled );
		var kept = CompiledInfo.Read( content.FullPath( "a.probe_c" ) ).Info;
		CollectionAssert.AreEqual( compiled.Inputs, kept.Inputs );
		CollectionAssert.AreEquivalent( compiled.Special, kept.Special );
		CollectionAssert.AreEqual( compiled.Children, kept.Children );

		content.Write( "kid.txt", "" );
		Assert.AreEqual( BuildOutcome.Compiled, Build( "a.probe", keeping ).Outcome );
		Assert.AreEqual( 2, kid.Compiled );
	}

	[TestMethod]
	public void SharedChildrenAreCompiledOnceByThemselves()
	{
		content.Write( "a.probe", "share made/one.kid" );
		content.Write( "b.probe", "share made/one.kid" );
		var keeping = Options with { KeepCurrentChildren = true };
		Assert.AreEqual( (BuildOutcome.Compiled, "a.probe"), Build( "a.probe", keeping ) );
		Assert.AreEqual( (BuildOutcome.Compiled, "b.probe"), Build( "b.probe", keeping ) );
		Assert.AreEqual( 1, kid.Compiled );
		Assert.AreEqual( (BuildOutcome.Current, ""), Build( "a.probe", keeping ) );

		// The same bytes as in a content build, which has it made first
		var info = CompiledInfo.Read( content.FullPath( "a.probe_c" ) ).Info;
		CollectionAssert.AreEqual( new[] { "made/one.kid" }, info.Reads.ToArray() );
		Assert.AreEqual( 0, info.Children.Count );
		var session = new CompileSession( Options with { DeclareChildren = true } );
		Assert.IsTrue( session.Compile( "a.probe" ) );
		CollectionAssert.AreEqual( File.ReadAllBytes( content.FullPath( "a.probe_c" ) ), session.Outputs.Single().Data );

		// What it's made from is only checked with what needs it, as it has no source
		content.Write( "kid.txt", "" );
		StringAssert.Contains( CurrentCheck.Check( Options, "a.probe" ).Reason, "kid.txt" );
		Assert.AreEqual( BuildOutcome.Compiled, Build( "a.probe", keeping ).Outcome );
		Assert.AreEqual( 2, kid.Compiled );

		File.Delete( content.FullPath( "made/one.kid_c" ) );
		Assert.AreEqual( BuildOutcome.Compiled, Build( "a.probe", keeping ).Outcome );
		Assert.AreEqual( 3, kid.Compiled );

		kid.Broken = true;
		Assert.AreEqual( BuildOutcome.Failed, new AssetBuilder( Options ).Build( "a.probe", force: true ) );
	}

	[TestMethod]
	public void ReadsTheSharedFileInItsOwnMount()
	{
		content.Write( "a.probe", "share made/one.kid", "core" );
		foreach ( var mod in new[] { "core", "game" } ) content.Write( "made/one.kid_c", new CompiledResource().ToArray(), mod );

		var session = new CompileSession( Options with { DeclareChildren = true } );
		Assert.IsTrue( session.Compile( content.FullPath( "a.probe", "core" ) ), string.Join( "\n", session.Messages ) );
		var kid = content.FullPath( "made/one.kid", "core" ).Replace( '\\', '/' );
		CollectionAssert.Contains( BuildReport.Of( session, true, x => x.Path ), $"prereq\t{kid}\t{kid}_c" );
	}

	[TestMethod]
	public void LeavesWhatItCantTell()
	{
		content.Write( "a.probe", "child made/one.kid" );
		var session = new CompileSession( Options );
		session.Compile( "a.probe" );
		var info = session.Outputs[^1].Info;
		info.Special.RemoveAll( x => x.Compiler == "ResourceCompiler" );
		var file = new CompiledResource();
		file.Add( "RERL", CompiledResource.References( ["made/one.kid"] ), 8 );
		file.Add( "REDI", info.ToBlock(), 8 );
		content.Write( "a.probe_c", file.ToArray() );

		Assert.AreEqual( BuildOutcome.Unknown, new AssetBuilder( Options ) { LeaveUnknown = true }.Build( "a.probe" ) );
		Assert.AreEqual( BuildOutcome.Compiled, Build( "a.probe" ).Outcome );
	}

	[TestMethod]
	public void ReportsWhatACompileDid()
	{
		content.Write( "a.probe", "read b.probe\nfile note.txt\nshare made/one.kid" );
		content.Write( "b.probe", "" );
		content.Write( "note.txt", "1" );
		string Full( string path ) => content.FullPath( path ).Replace( '\\', '/' );

		var options = Options with { DeclareChildren = true };
		var describing = new CompileSession( options with { Describing = true } );
		Assert.IsTrue( describing.Compile( "a.probe" ) );
		var shared = $"source\t{Full( "made/one.kid" )}\t{CompileSession.Checksum( "shared"u8 ):x8}\t{Convert.ToHexString( "shared"u8 )}";
		CollectionAssert.AreEqual( new[] { "buildreport\t1", $"prereq\t{Full( "b.probe" )}\t", $"prereq\t{Full( "made/one.kid" )}\t", shared, "result\t1" },
			BuildReport.Of( describing, true, _ => null ) );

		new AssetBuilder( options ).Build( "b.probe" );
		var child = new CompileSession( options );
		Assert.IsTrue( child.Compile( Full( "made/one.kid" ), "shared"u8.ToArray(), 5, asChild: true ), string.Join( "\n", child.Messages ) );
		content.Write( "made/one.kid_c", child.Outputs.Single().Data );

		var session = new CompileSession( options );
		Assert.IsTrue( session.Compile( "a.probe" ), string.Join( "\n", session.Messages ) );
		var report = BuildReport.Of( session, true, x => $"staging/{x.Path}" );
		content.Write( "a.probe_c", session.Outputs.Single().Data );

		Assert.AreEqual( "output\tstaging/a.probe_c", report[1] );
		CollectionAssert.IsSubsetOf( new[]
		{
			$"input\t2\t{CompileSession.Checksum( File.ReadAllBytes( Full( "a.probe" ) ) ):x8}\t{Full( "a.probe" )}",
			$"input\t1\t00000000\t{Full( "a.alt" )}",
			$"input\t3\t{CompileSession.Checksum( "1"u8 ):x8}\t{Full( "note.txt" )}",
			$"input\t6\t{CompileSession.Checksum( File.ReadAllBytes( Full( "b.probe_c" ) ) ):x8}\t{Full( "b.probe_c" )}",
			"special\tCompileProbe\t0\t00000001\tProbe Version",
			"arg\tquality",
			$"prereq\t{Full( "b.probe" )}\t{Full( "b.probe_c" )}",
			shared,
		}, report );

		var check = CurrentCheck.Check( options, "a.probe" );
		Assert.IsTrue( check.Current, check.Reason );
		var adopted = BuildReport.Of( options, check, false );
		CollectionAssert.AreEquivalent( report.Skip( 2 ).Where( x => !x.StartsWith( "source" ) ).ToArray(), adopted.Skip( 2 ).ToArray() );

		Assert.IsTrue( CurrentCheck.Check( options, Full( "made/one.kid" ), true, 5 ).Current );
		Assert.IsFalse( CurrentCheck.Check( options, Full( "made/one.kid" ), true, 6 ).Current, "Made from something else" );
	}
}
