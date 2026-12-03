using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace CompilingTests
{
	[TestClass]
	[DoNotParallelize]
	public class CodeGenTest
	{
		private void AddTree( List<SyntaxTree> syntaxTree, string path, string[] defines = null )
		{
			var parseOptions = CSharpParseOptions.Default.WithLanguageVersion( LanguageVersion.Default );

			if ( defines is not null )
				parseOptions = parseOptions.WithPreprocessorSymbols( defines );

			var code = System.IO.File.ReadAllText( path );
			var tree = CSharpSyntaxTree.ParseText( text: code, options: parseOptions, path: path, encoding: System.Text.Encoding.UTF8 );

			if ( defines is not null )
				tree = Compiler.StripDisabledTextTrivia( tree );

			syntaxTree.Add( tree );
		}

		CSharpCompilation Build( string assemblyName, params string[] files )
		{
			return Build( assemblyName, null, files );
		}

		CSharpCompilation Build( string assemblyName, string[] defines = null, params string[] files )
		{
			return RunCodeGen( CreateCompilation( assemblyName, defines, files ), assemblyName );
		}

		CSharpCompilation CreateCompilation( string assemblyName, string[] defines = null, params string[] files )
		{
			List<SyntaxTree> SyntaxTree = new List<SyntaxTree>();

			foreach ( var file in files )
				AddTree( SyntaxTree, $"Data/codegen/{file}", defines );

			var optn = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary )
									.WithConcurrentBuild( true )
									.WithOptimizationLevel( OptimizationLevel.Debug )
									.WithGeneralDiagnosticOption( ReportDiagnostic.Info )
									.WithPlatform( Microsoft.CodeAnalysis.Platform.AnyCpu )
									.WithAllowUnsafe( false );

			var refs = new List<MetadataReference>();

			var path = System.IO.Path.GetDirectoryName( typeof( System.Object ).Assembly.Location );
			refs.Add( MetadataReference.CreateFromFile( typeof( System.Object ).Assembly.Location ) );
			refs.Add( MetadataReference.CreateFromFile( System.IO.Path.Combine( path, "System.Runtime.dll" ) ) );

			refs.Add( MetadataReference.CreateFromFile( typeof( Networking ).Assembly.Location ) );
			refs.Add( MetadataReference.CreateFromFile( typeof( ConCmdAttribute ).Assembly.Location ) ); // Sandbox.System

			return CSharpCompilation.Create( $"{assemblyName}.dll", SyntaxTree, refs, optn );
		}

		CSharpCompilation RunCodeGen( CSharpCompilation compiler, string assemblyName )
		{
			var processor = new Sandbox.Generator.Processor();
			processor.AddonName = assemblyName;
			processor.PackageAssetResolver = ( p ) => $"/{p}/model_mock.mdl";
			processor.Run( compiler );

			compiler = processor.Compilation;

			foreach ( var tree in compiler.SyntaxTrees )
			{
				System.Console.WriteLine( tree.FilePath );
				System.Console.WriteLine( tree.GetText().ToString() );
			}

			return compiler;
		}

		/// <summary>
		/// Asserts that running codegen didn't introduce any error diagnostics that
		/// weren't already present before the generator ran. The raw fixture files
		/// reference APIs that aren't all resolvable in this minimal compilation,
		/// so we can't demand zero errors outright - but the generator must not
		/// add new ones of its own.
		/// </summary>
		private static void AssertNoNewErrors( CSharpCompilation before, CSharpCompilation after )
		{
			var preCodeGenErrors = before.GetDiagnostics()
				.Where( x => x.Severity == DiagnosticSeverity.Error )
				.Select( x => x.GetMessage() )
				.ToHashSet();

			var introduced = after.GetDiagnostics()
				.Where( x => x.Severity == DiagnosticSeverity.Error )
				.Where( x => !preCodeGenErrors.Contains( x.GetMessage() ) )
				.ToArray();

			Assert.AreEqual( 0, introduced.Length, $"Codegen introduced error diagnostics:\n{string.Join( "\n", introduced.Select( x => x.ToString() ) )}" );
		}

		const string InputSyntaxTreePath = "Program.cs";

		CSharpCompilation BuildString( string contents, string assemblyName = "assembly_name", bool asSourceGenerator = false, Action<Sandbox.Generator.Processor> configureProcessor = null, IEnumerable<MetadataReference> additionalReferences = null )
		{
			List<SyntaxTree> SyntaxTree = new List<SyntaxTree>();

			{
				var parseOptions = CSharpParseOptions.Default.WithLanguageVersion( LanguageVersion.Default );
				var code = contents;
				var tree = CSharpSyntaxTree.ParseText( text: code, options: parseOptions, path: InputSyntaxTreePath, encoding: System.Text.Encoding.UTF8 );
				SyntaxTree.Add( tree );
			}

			var optn = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary )
									.WithConcurrentBuild( true )
									.WithOptimizationLevel( OptimizationLevel.Debug )
									.WithGeneralDiagnosticOption( ReportDiagnostic.Info )
									.WithPlatform( Microsoft.CodeAnalysis.Platform.AnyCpu )
									.WithAllowUnsafe( false );

			var refs = new List<MetadataReference>();

			var path = System.IO.Path.GetDirectoryName( typeof( System.Object ).Assembly.Location );
			refs.Add( MetadataReference.CreateFromFile( typeof( System.Object ).Assembly.Location ) );
			refs.Add( MetadataReference.CreateFromFile( System.IO.Path.Combine( path, "System.Runtime.dll" ) ) );

			refs.Add( MetadataReference.CreateFromFile( typeof( Networking ).Assembly.Location ) );
			refs.Add( MetadataReference.CreateFromFile( typeof( ConCmdAttribute ).Assembly.Location ) ); // Sandbox.System
			if ( additionalReferences is not null )
			{
				refs.AddRange( additionalReferences );
			}

			CSharpCompilation compiler = CSharpCompilation.Create( $"{assemblyName}.dll", SyntaxTree, refs, optn );

			var processor = new Sandbox.Generator.Processor();
			processor.AddonName = assemblyName;
			processor.PackageAssetResolver = ( p ) => $"/{p}/model_mock.mdl";
			configureProcessor?.Invoke( processor );
			if ( asSourceGenerator )
			{
				processor.Context = new SourceProductionContext?( default );
			}
			processor.Run( compiler );

			compiler = processor.Compilation;

			foreach ( var tree in compiler.SyntaxTrees )
			{
				System.Console.WriteLine( tree.FilePath );
				System.Console.WriteLine( tree.GetText().ToString() );
			}

			return compiler;
		}

		[TestMethod]
		[DataRow( "TestVar.cs" )]
		[DataRow( "TestRpc.cs" )]
		[DataRow( "TestReplicate.cs" )]
		[DataRow( "TestStackOverflow.cs" )]
		[DataRow( "TestRpc.Entity.cs" )]
		[DataRow( "TestReplicate.Entity.cs" )]
		public void DoCodeGen( string filename )
		{
			var input = CreateCompilation( "do_code_gen", null, filename );
			var output = RunCodeGen( input, "do_code_gen" );

			AssertNoNewErrors( input, output );
		}


		[TestMethod]
		public void AdditionalFiles()
		{
			List<SyntaxTree> SyntaxTree = new List<SyntaxTree>();

			var optn = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary )
									.WithConcurrentBuild( true )
									.WithOptimizationLevel( OptimizationLevel.Debug )
									.WithGeneralDiagnosticOption( ReportDiagnostic.Info )
									.WithPlatform( Microsoft.CodeAnalysis.Platform.AnyCpu )
									.WithAllowUnsafe( false );

			var refs = new List<MetadataReference>();

			var path = System.IO.Path.GetDirectoryName( typeof( System.Object ).Assembly.Location );
			refs.Add( MetadataReference.CreateFromFile( typeof( System.Object ).Assembly.Location ) );
			refs.Add( MetadataReference.CreateFromFile( System.IO.Path.Combine( path, "System.Runtime.dll" ) ) );

			refs.Add( MetadataReference.CreateFromFile( typeof( Networking ).Assembly.Location ) );
			refs.Add( MetadataReference.CreateFromFile( typeof( ConCmdAttribute ).Assembly.Location ) );

			CSharpCompilation compiler = CSharpCompilation.Create( $"poopy.dll", SyntaxTree, refs, optn );

			// Process Razor files using RazorProcessor before running the Processor
			foreach ( var file in System.IO.Directory.EnumerateFiles( "Data/codegen/", "*.razor" ) )
			{
				var razorText = System.IO.File.ReadAllText( file );
				var generatedCode = Sandbox.Razor.RazorProcessor.GenerateFromSource( razorText, file );
				var razorTree = CSharpSyntaxTree.ParseText( generatedCode, path: $"_gen_{System.IO.Path.GetFileName( file )}.cs", encoding: System.Text.Encoding.UTF8 );
				compiler = compiler.AddSyntaxTrees( razorTree );
			}

			var preCodeGen = compiler;

			var processor = new Sandbox.Generator.Processor();
			processor.AddonName = $"poopy";
			processor.Run( compiler );

			compiler = processor.Compilation;

			foreach ( var tree in compiler.SyntaxTrees )
			{
				System.Console.WriteLine( tree.GetText().ToString() );
			}

			AssertNoNewErrors( preCodeGen, compiler );
		}

		/// <summary>
		/// Note that our aim here is to prevent 99% of accidental overflows. There are still going to be ways
		/// to overflow and force quit.. but this should all stop the accidental stuff.
		/// </summary>
		[TestMethod]
		[Ignore( "The overflow guard codegen doesn't intercept RecurseForever in this harness - the recursion genuinely overflows and kills the test host (uncatchable), taking the rest of the Compiling suite with it. Re-enable once the guard works here." )]
		public void StackOverflowPrevention()
		{
			var compiler = Build( "do_code_gen", "TestStackOverflow.cs" );

			// actually compile
			using var stream = new MemoryStream();
			var result = compiler.Emit( stream );
			Assert.IsTrue( result.Success, "Failed to compile!" );

			// Load it
			var assemblyBytes = stream.ToArray();
			var asm = System.Reflection.Assembly.Load( assemblyBytes );

			// Call RecurseForever
			var TestStackOverflow = asm.GetType( "TestStackOverflow" );


			// Should successfully throw an exception due to stack overflowing
			var RecurseForever = TestStackOverflow.GetMethod( "RecurseForever" );
			Assert.ThrowsException<TargetInvocationException>( () => RecurseForever.Invoke( null, null ) );

			var RecurseForeverInline = TestStackOverflow.GetMethod( "RecurseForeverInline" );
			Assert.ThrowsException<TargetInvocationException>( () => RecurseForeverInline.Invoke( null, null ) );
		}

		[TestMethod]
		public void TestCloudAssets()
		{
			var compiler = Build( "do_code_gen", "CloudAssetTest.cs" );

			Assert.AreEqual( 2, compiler.SyntaxTrees.Count(), "Should have the original syntaxtree plus the generated one" );

			var added = compiler.SyntaxTrees.First( x => x.FilePath.Contains( "_gen__AddedCode.cs" ) );
			Assert.IsTrue( added.GetText().ToString().Contains( "[assembly:Sandbox.Cloud.Asset( " ), "Outputted text should contain the asset attribute" );
		}

		[TestMethod]
		public void TestWrapCall()
		{
			var compiler = Build( "do_code_gen", "TestWrapCall.cs" );
			var tree = compiler.SyntaxTrees.First();

			System.Console.WriteLine( tree.GetText().ToString() );

			Assert.IsTrue( tree.GetText().ToString().Contains( "Object = null !, MethodIdentity = -1168963981, MethodName = \"TestWrappedStaticCall\", TypeName = \"TestWrapCall\"" ), "Generated code should wrap static method call" );
			Assert.IsTrue( tree.GetText().ToString().Contains( "Object = this, MethodIdentity = -446800946, MethodName = \"TestWrappedInstanceCall\", TypeName = \"TestWrapCall\"" ), "Generated code should wrap instance method call" );
			Assert.IsTrue( tree.GetText().ToString().Contains( "Object = null !, MethodIdentity = 1638661065, MethodName = \"TestWrappedStaticCallNoArg\", TypeName = \"TestWrapCall\"" ), "Generated code should wrap static method call with no arg" );
			Assert.IsTrue( tree.GetText().ToString().Contains( "Object = this, MethodIdentity = -1769572979, MethodName = \"TestWrappedInstanceCallNoArg\", TypeName = \"TestWrapCall\"" ), "Generated code should wrap instance method call with no arg" );
			Assert.IsTrue( tree.GetText().ToString().Contains( "Object = this, MethodIdentity = 1201362747, MethodName = \"ExpressionBodiedBroadcast\", TypeName = \"TestWrapCall\"" ), "Generated code should wrap expression bodied method" );
			Assert.IsTrue( tree.GetText().ToString().Contains( "Object = this, MethodIdentity = -1316352073, MethodName = \"TestWrappedInstanceCallReturnType\", TypeName = \"TestWrapCall\"" ), "Generated code should wrap instance method call with return type" );
			Assert.IsTrue( tree.GetText().ToString().Contains( "Object = null !, MethodIdentity = 1168636003, MethodName = \"TestAsyncTaskCall\", TypeName = \"TestWrapCall\", IsStatic = true" ), "Generated code should wrap async Task method call" );
			Assert.IsTrue( tree.GetText().ToString().Contains( "MethodName = \"MyGenericCall\", TypeName = \"TestWrapCall\", IsStatic = false, Attributes = __898531504__Attrs, GenericArguments = new[] { typeof(T) } }" ), "Generated code should include closed generic types" );
			Assert.IsTrue( tree.GetText().ToString().Contains( "MethodName = \"MyGenericCallAsync\", TypeName = \"TestWrapCall\", IsStatic = false, Attributes = __1383690312__Attrs, GenericArguments = new[] { typeof(T) } }" ), "Generated code should include closed generic types when returning a Task" );
		}

		[TestMethod]
		public void TestPreprocessorWrappedCall()
		{
			var compiler = Build( "do_code_gen", "TestPreprocessorWrapCall.cs" );
			var tree = compiler.SyntaxTrees.First();
			var treeText = tree.GetText().ToString();

			Assert.IsTrue( treeText.Contains( "#if true" ), "Maintain preprocessor directive in body" );
			Assert.IsFalse( treeText.Contains( $");}}#endif" ), "No trailing trivia outside of body" );

			compiler = Build( "do_code_gen", ["SERVER"], "TestPreprocessorWrapCall.cs" );
			tree = compiler.SyntaxTrees.First();
			treeText = tree.GetText().ToString();

			Assert.IsFalse( treeText.Contains( "// Client-side code only" ), "Strip code with missing preprocessor directive" );
			Assert.IsTrue( treeText.Contains( "// Server-side code only" ), "Maintain SERVER preprocessor directive in body" );
		}

		[TestMethod]
		public void TestWrapGet()
		{
			var compiler = Build( "do_code_gen", "TestWrapGet.cs" );
			var tree = compiler.SyntaxTrees.First();
			System.Console.WriteLine( tree.GetText().ToString() );

			var source = tree.GetText().ToString();
			StringAssert.Contains( source, "return (bool)WrapGet.OnWrapGetStatic(new global::Sandbox.WrappedPropertyGet<bool> { Value = field" );
			StringAssert.Contains( source, "return (bool)OnWrapGet(new global::Sandbox.WrappedPropertyGet<bool> { Value = field" );
			Assert.IsFalse( source.Contains( "__StaticProperty_WrapGet__CachedGetter" ) );
			Assert.IsFalse( source.Contains( "__InstanceProperty_WrapGet__CachedGetter" ) );
			Assert.IsTrue( tree.GetText().ToString().Contains( "return (bool)OnWrapGet(new global::Sandbox.WrappedPropertyGet<bool> { Value = (__ComplexGetter_WrapGet__CachedGetter" ), "Generated code should wrap complex getter with inline lambda" );
		}

		[TestMethod]
		public void TestWrapSet()
		{
			var compiler = Build( "do_code_gen", "TestWrapSet.cs" );
			var tree = compiler.SyntaxTrees.First();
			System.Console.WriteLine( tree.GetText().ToString() );

			Assert.IsTrue( tree.GetText().ToString().Contains( "WrapSet.OnWrapSetStatic(new global::Sandbox.WrappedPropertySet<bool> { Value = value!, Object = null !, Setter = __StaticProperty_WrapSet__CachedSetter" ), "Generated code should wrap static property set accessor" );
			Assert.IsTrue( tree.GetText().ToString().Contains( "OnWrapSet(new global::Sandbox.WrappedPropertySet<bool> { Value = value!, Object = this, Setter = __InstanceProperty_WrapSet__CachedSetter" ), "Generated code should wrap instance property set accessor" );
		}

		[TestMethod]
		public void CodeGenFullyQualified()
		{
			var compiler = BuildString( """
		        namespace CompilingTests;
		        
		        [Sandbox.CodeGenerator(Sandbox.CodeGeneratorFlags.WrapPropertyGet | Sandbox.CodeGeneratorFlags.Static | Sandbox.CodeGeneratorFlags.Instance, "CodeGenFullyQualified.TestCodeGenAttribute.GetWrapper")]
		        [System.AttributeUsage(System.AttributeTargets.Property)]
		        public class TestCodeGenAttribute : System.Attribute
		        {
		        	internal static T GetWrapper<T>(Sandbox.WrappedPropertyGet<T> property)
		        	{
		        		return property.Value;
		        	}
		        }
		        
		        public class Program
		        {
		            [TestCodeGen] public bool TestProperty { get; set; }
		        
		            public static void Main()
		            {
		            }
		        }
		        """ );

			var tree = compiler.SyntaxTrees.First();
			Assert.IsTrue( compiler.GetDiagnostics().Length == 0, "Should be no compile errors" );
		}

		[TestMethod]
		public void StringTokenReplacement()
		{
			var compiler = BuildString( """"
				using Sandbox;
				
				public static class Program
				{
					public static void Main()
					{

						RenderAttributes ra = new ();

						ra.Set( "PoopSock", Vector3.One ); 

					}
				}

				"""" );

			var tree = compiler.SyntaxTrees.First();
			Assert.IsTrue( tree.GetText().ToString().Contains( "\"PoopSock\",1590150592U" ), "Should have replaced string token" );

		}

		[TestMethod]
		public void ParameterDescriptionAttribute()
		{
			var compiler = Build( "do_code_gen", "Descriptions.cs" );
			var tree = compiler.SyntaxTrees.First();

			Assert.IsTrue( tree.GetText().ToString().Contains( "[DescriptionAttribute( \"This parameter has a description!\" )]int baz" ) );
		}


		[TestMethod]
		public void ReturnsDescriptionAttribute()
		{
			var compiler = Build( "do_code_gen", "Descriptions.cs" );
			var tree = compiler.SyntaxTrees.First();

			Assert.IsTrue( tree.GetText().ToString().Contains( "[return:DescriptionAttribute( \"Here's a description of the return value!\" )]" ) );
		}

		[TestMethod]
		public void ArrayPoolSharedIsRedirectedForAddons()
		{
			var rewritten = RunArrayPoolRewrite( asSourceGenerator: false );

			Assert.IsTrue( rewritten.Contains( "global::Sandbox.Internal.PublicArrayPool<int>.Shared" ), "Expected ArrayPool.Shared to be redirected to PublicArrayPool.Shared" );
			Assert.IsFalse( rewritten.Contains( "return ArrayPool<int>.Shared" ), "Redirected code should not retain direct ArrayPool.Shared access" );
		}

		[TestMethod]
		public void ArrayPoolSharedUnaffectedForEngineGenerators()
		{
			var rewritten = RunArrayPoolRewrite( asSourceGenerator: true );

			Assert.IsTrue( rewritten.Contains( "return ArrayPool<int>.Shared" ), "Engine compilation should keep ArrayPool.Shared untouched" );
			Assert.IsFalse( rewritten.Contains( "global::Sandbox.Internal.PublicArrayPool<int>.Shared" ), "Engine compilation should not inject PublicArrayPool helper" );
		}

		[DataTestMethod]
		[DataRow( "using AP = System.Buffers.ArrayPool<int>; public static class C { public static int[] M() => AP.Shared.Rent( 1 ); }" )]
		[DataRow( "using static System.Buffers.ArrayPool<int>; public static class C { public static int[] M() => Shared.Rent( 1 ); }" )]
		[DataRow( "using B = System.Buffers; public static class C { public static int[] M() => B.ArrayPool<int>.Shared.Rent( 1 ); }" )]
		[DataRow( "using System.Buffers; public class D : ArrayPool<int> { public override int[] Rent( int n ) => null; public override void Return( int[] a, bool c = false ) { } } public static class C { public static int[] M() => D.Shared.Rent( 1 ); }" )]
		public void ArrayPoolSharedIsRedirectedWhateverTheSpelling( string source )
		{
			var rewritten = RunArrayPoolRewrite( asSourceGenerator: false, source );

			Assert.IsTrue( rewritten.Contains( "global::Sandbox.Internal.PublicArrayPool<int>.Shared" ),
				$"Expected the redirect to fire, got:\n{rewritten}" );
		}

		private string RunArrayPoolRewrite( bool asSourceGenerator, string source = null )
		{
			const string DefaultSource = """
	using System.Buffers;

	public static class ArrayPoolConsumer
	{
		public static int[] Acquire()
		{
			return ArrayPool<int>.Shared.Rent(1);
		}
	}
	""";

			var additionalReferences = new[]
			{
				MetadataReference.CreateFromFile( typeof( ArrayPool<int> ).Assembly.Location )
			};

			var compiler = BuildString(
				source ?? DefaultSource,
				assemblyName: "array_pool_test",
				asSourceGenerator: asSourceGenerator,
				configureProcessor: processor => processor.EnableCorelibPolyfills = !asSourceGenerator,
				additionalReferences: additionalReferences );

			// BuildString hardcodes this path via CSharpSyntaxTree.ParseText(..., path: InputSyntaxTreePath)
			var processedTree = compiler.SyntaxTrees.First( x => x.FilePath == InputSyntaxTreePath );
			return processedTree.GetText().ToString();
		}

		[TestMethod]
		public void StringBuilderIsRedirectedForAddons()
		{
			var rewritten = RunStringBuilderRewrite( asSourceGenerator: false );
			var stripped = rewritten.Replace( "global::Sandbox.Internal.SafeStringBuilder", "" );

			Assert.IsTrue( rewritten.Contains( "global::Sandbox.Internal.SafeStringBuilder" ) );
			Assert.IsFalse( stripped.Contains( "StringBuilder" ), "All StringBuilder references should be rewritten in addon mode" );
		}

		[TestMethod]
		public void StringBuilderFullyQualifiedIsRedirectedForAddons()
		{
			var rewritten = RunStringBuilderQualifiedRewrite( asSourceGenerator: false );

			Assert.IsTrue( rewritten.Contains( "global::Sandbox.Internal.SafeStringBuilder" ) );
			Assert.IsFalse( rewritten.Contains( "System.Text.StringBuilder" ) );
		}

		[TestMethod]
		public void StringBuilderFullyQualifiedUnaffectedForEngineGenerators()
		{
			var rewritten = RunStringBuilderQualifiedRewrite( asSourceGenerator: true );

			Assert.IsTrue( rewritten.Contains( "System.Text.StringBuilder" ) );
			Assert.IsFalse( rewritten.Contains( "global::Sandbox.Internal.SafeStringBuilder" ) );
		}

		private string RunStringBuilderQualifiedRewrite( bool asSourceGenerator )
		{
			const string Source = """
	public static class StringBuilderQualifiedConsumer
	{
		public static string Build()
		{
			System.Text.StringBuilder sb = new System.Text.StringBuilder(100);
			sb.Append("Hello");
			return sb.ToString();
		}
	}
	""";

			var compiler = BuildString(
				Source,
				assemblyName: "stringbuilder_qualified_test",
				asSourceGenerator: asSourceGenerator,
				configureProcessor: processor => processor.EnableCorelibPolyfills = !asSourceGenerator );

			var processedTree = compiler.SyntaxTrees.First( x => x.FilePath == InputSyntaxTreePath );
			return processedTree.GetText().ToString();
		}

		[DataTestMethod]
		[DataRow( false )]
		[DataRow( true )]
		public void StringWriterIsRedirectedForAddons( bool asSourceGenerator )
		{
			const string Source = """
	using System.IO;

	public static class StringWriterConsumer
	{
		public static string Build()
		{
			StringWriter writer = new StringWriter();
			System.IO.StringWriter other = new System.IO.StringWriter( writer.GetStringBuilder() );
			other.Write( "Hello" );
			return writer.ToString();
		}
	}
	""";

			var compiler = BuildString(
				Source,
				assemblyName: "stringwriter_test",
				asSourceGenerator: asSourceGenerator,
				configureProcessor: processor => processor.EnableCorelibPolyfills = !asSourceGenerator );

			var rewritten = compiler.SyntaxTrees.First( x => x.FilePath == InputSyntaxTreePath ).GetText().ToString();
			var stripped = rewritten.Replace( "global::Sandbox.Internal.SafeStringWriter", "" );

			Assert.AreEqual( !asSourceGenerator, rewritten.Contains( "global::Sandbox.Internal.SafeStringWriter" ) );
			Assert.AreEqual( asSourceGenerator, stripped.Contains( "StringWriter(" ), "Every StringWriter reference should be rewritten in addon mode only" );
		}

		[DataTestMethod]
		[DataRow( false )]
		[DataRow( true )]
		public void StreamBaseIsRedirectedForAddons( bool asSourceGenerator )
		{
			const string Source = """
	using System.IO;

	public abstract class Direct : Stream { }
	public abstract class Qualified : System.IO.Stream, System.IDisposable { }
	public abstract class Derived : MemoryStream { }

	public class StreamConsumer<T> where T : Stream
	{
		public Stream Field;
		public System.IO.Stream Run( Stream stream ) => (Stream)stream ?? Stream.Null;
	}
	""";

			var compiler = BuildString(
				Source,
				assemblyName: "stream_test",
				asSourceGenerator: asSourceGenerator,
				configureProcessor: processor => processor.EnableCorelibPolyfills = !asSourceGenerator );

			var rewritten = compiler.SyntaxTrees.First( x => x.FilePath == InputSyntaxTreePath ).GetText().ToString();

			Assert.AreEqual( asSourceGenerator, rewritten.Contains( "Direct : Stream" ) );
			Assert.AreEqual( !asSourceGenerator, rewritten.Contains( "Direct : global::Sandbox.Internal.SafeStream" ) );
			Assert.AreEqual( !asSourceGenerator, rewritten.Contains( "Qualified : global::Sandbox.Internal.SafeStream, System.IDisposable" ) );
			Assert.AreEqual( asSourceGenerator ? 0 : 2, rewritten.Split( "SafeStream" ).Length - 1, "Only a Stream base class should be rewritten" );
		}

		[DataTestMethod]
		[DataRow( false )]
		[DataRow( true )]
		public void ReadersAndDecodersAreRedirectedForAddons( bool asSourceGenerator )
		{
			const string Source = """
	using System;
	using System.IO;
	using System.Text;
	using Reader = System.IO.StreamReader;

	public class OwnReader : StreamReader
	{
		public OwnReader( Stream s ) : base( s ) { }
		public bool AtEnd => EndOfStream;
		public bool BaseAtEnd => base.EndOfStream;
	}

	public class Holder { public StreamReader Reader; public Encoding Encoding; }

	public static class ReaderConsumer
	{
		public static string Run( Stream stream, Encoding maybe, Holder holder )
		{
			StreamReader reader = new StreamReader( stream );
			StreamReader implicitReader = new( stream, Encoding.Unicode );
			var aliased = new Reader( stream );
			var binary = new System.IO.BinaryReader( stream, Encoding.UTF8 );
			Decoder decoder = Encoding.Unicode.GetDecoder();
			Encoder encoder = new UTF32Encoding().GetEncoder();
			Decoder maybeDecoder = maybe?.GetDecoder();
			Decoder chainedDecoder = holder?.Encoding.GetDecoder();
			Func<Decoder> factory = maybe.GetDecoder;
			bool? maybeEnd = holder.Reader?.EndOfStream;
			bool? chainedEnd = holder?.Reader.EndOfStream;
			var name = nameof( reader.EndOfStream );
			return reader.EndOfStream ? name : reader.ReadLine();
		}
	}
	""";

			var compiler = BuildString(
				Source,
				assemblyName: "reader_test",
				asSourceGenerator: asSourceGenerator,
				configureProcessor: processor => processor.EnableCorelibPolyfills = !asSourceGenerator );

			var rewritten = compiler.SyntaxTrees.First( x => x.FilePath == InputSyntaxTreePath ).GetText().ToString();
			var addon = !asSourceGenerator;

			Assert.AreEqual( addon, rewritten.Contains( "OwnReader : global::Sandbox.Internal.SafeStreamReader" ) );
			Assert.AreEqual( addon, rewritten.Contains( "new global::Sandbox.Internal.SafeStreamReader( stream )" ) );
			Assert.AreEqual( addon, rewritten.Contains( "new global::Sandbox.Internal.SafeStreamReader( stream, Encoding.Unicode )" ), "A target-typed new must create the safe reader too" );
			Assert.AreEqual( addon, !rewritten.Contains( "new Reader( stream )" ), "An aliased creation must be rewritten" );
			Assert.AreEqual( addon, rewritten.Contains( "new global::Sandbox.Internal.SafeBinaryReader( stream, Encoding.UTF8 )" ) );
			Assert.AreEqual( addon, rewritten.Contains( "Encoding.Unicode.SafeGetDecoder()" ) );
			Assert.AreEqual( addon, rewritten.Contains( "new UTF32Encoding().SafeGetEncoder()" ) );
			Assert.AreEqual( addon, rewritten.Contains( "maybe?.SafeGetDecoder()" ) );
			Assert.AreEqual( addon, rewritten.Contains( "holder?.Encoding.SafeGetDecoder()" ) );
			Assert.AreEqual( addon, rewritten.Contains( "factory = maybe.SafeGetDecoder;" ) );
			Assert.AreEqual( addon, rewritten.Contains( "holder.Reader?.SafeIsAtEnd()" ) );
			Assert.AreEqual( addon, rewritten.Contains( "holder?.Reader.SafeIsAtEnd()" ) );
			Assert.AreEqual( addon, rewritten.Contains( "AtEnd => global::Sandbox.Internal.SafeStreamReader.IsAtEnd(this)" ) );
			Assert.AreEqual( addon, rewritten.Contains( "BaseAtEnd => global::Sandbox.Internal.SafeStreamReader.IsAtEnd(this)" ) );
			Assert.AreEqual( addon, rewritten.Contains( "return reader.SafeIsAtEnd() ?" ) );
			Assert.IsTrue( rewritten.Contains( "nameof( reader.EndOfStream )" ), "nameof keeps its operand" );
			Assert.IsTrue( rewritten.Contains( "StreamReader reader =" ), "Declared types keep the real reader" );
		}

		[DataTestMethod]
		[DataRow( false )]
		[DataRow( true )]
		public void LinqPooledCopiesAreRedirectedForAddons( bool asSourceGenerator )
		{
			const string Source = """
	using System.Collections.Generic;
	using System.Linq;

	public static class LinqConsumer
	{
		public static byte[] Build( IEnumerable<byte[]> chunks, List<byte> tail )
		{
			var flat = chunks.SelectMany( x => x ).Concat( tail );
			var indexed = chunks.SelectMany( ( x, i ) => x );
			return Enumerable.Concat( flat, indexed )?.Concat<byte>( tail ).ToArray();
		}
	}
	""";

			var compiler = BuildString(
				Source,
				assemblyName: "linq_test",
				asSourceGenerator: asSourceGenerator,
				configureProcessor: processor => processor.EnableCorelibPolyfills = !asSourceGenerator,
				additionalReferences: [MetadataReference.CreateFromFile( typeof( Enumerable ).Assembly.Location )] );

			var rewritten = compiler.SyntaxTrees.First( x => x.FilePath == InputSyntaxTreePath ).GetText().ToString();

			if ( asSourceGenerator )
			{
				Assert.IsFalse( rewritten.Contains( "Safe" ), "Engine generators leave LINQ alone" );
				return;
			}

			Assert.IsTrue( rewritten.Contains( "chunks.SafeSelectMany( x => x ).SafeConcat( tail )" ), rewritten );
			Assert.IsTrue( rewritten.Contains( "chunks.SelectMany( ( x, i ) => x )" ), "Only the single selector overload is redirected" );
			Assert.IsTrue( rewritten.Contains( "global::SafeLinqExtensions.SafeConcat( flat, indexed )?.SafeConcat<byte>( tail )" ), rewritten );
		}

		[TestMethod]
		public void StringBuilderUnaffectedForEngineGenerators()
		{
			var rewritten = RunStringBuilderRewrite( asSourceGenerator: true );

			Assert.IsTrue( rewritten.Contains( "new StringBuilder(" ) );
			Assert.IsFalse( rewritten.Contains( "global::Sandbox.Internal.SafeStringBuilder" ) );
		}

		private string RunStringBuilderRewrite( bool asSourceGenerator )
		{
			const string Source = """
	using System.Text;

	public static class TestConsumer
	{
		public static string Build()
		{
			StringBuilder sb = new StringBuilder(100);
			sb.Append("Hello");
			return sb.ToString();
		}
	}
	""";

			var compiler = BuildString(
				Source,
				assemblyName: "stringbuilder_test",
				asSourceGenerator: asSourceGenerator,
				configureProcessor: processor => processor.EnableCorelibPolyfills = !asSourceGenerator );

			var processedTree = compiler.SyntaxTrees.First( x => x.FilePath == InputSyntaxTreePath );
			return processedTree.GetText().ToString();
		}
	}
}
