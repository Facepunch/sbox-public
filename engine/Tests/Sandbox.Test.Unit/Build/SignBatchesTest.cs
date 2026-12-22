using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Facepunch.Steps;

namespace BuildTests;

/// <summary>
/// <see cref="SignBatches"/>: every file to sign, in order, in command lines Windows can start.
/// </summary>
[TestClass]
public class SignBatchesTest
{
	const string Tool = @"C:\Users\runner\.dotnet\tools\sign.exe";
	const string Options = "code artifact-signing -ase \"https://weu.codesigning.azure.net/\" -asa \"account\" -ascp \"profile\" -v warning -m 16";

	/// <summary>A game/ like a Windows build's: about 1,100 binaries, the runtime's 196 among them.</summary>
	static List<string> GameFiles()
	{
		var root = @"D:\a\sbox\sbox\game";
		var files = new List<string>();
		for ( int i = 0; i < 196; i++ ) files.Add( Path.Combine( root, "bin", "dotnet", "shared", "Microsoft.NETCore.App", "11.0.1", $"System.Runtime.Library{i}.dll" ) );
		for ( int i = 0; i < 900; i++ ) files.Add( Path.Combine( root, "bin", "win64", $"module{i}.dll" ) );
		return files;
	}

	[TestMethod]
	public void EveryFileIsSignedOnceInOrder()
	{
		var files = GameFiles();
		var batches = SignBatches.Split( files, SignBatches.ArgumentRoom( Tool, Options ) );

		Assert.IsTrue( batches.Count > 1, "these don't fit one command line" );
		CollectionAssert.AreEqual( files, batches.SelectMany( b => b ).ToList() );
		Assert.IsTrue( batches.All( b => b.Count > 0 ) );
	}

	[TestMethod]
	public void EachCommandLineFitsWhatWindowsStarts()
	{
		var files = GameFiles();
		var all = $"\"{Tool}\" {Options} {SignBatches.Arguments( files )}";
		Assert.IsTrue( all.Length > SignBatches.CommandLineLimit, $"one command line for all of them would start ({all.Length} characters)" );

		foreach ( var batch in SignBatches.Split( files, SignBatches.ArgumentRoom( Tool, Options ) ) )
		{
			var commandLine = $"\"{Tool}\" {Options} {SignBatches.Arguments( batch )}";
			Assert.IsTrue( commandLine.Length < SignBatches.CommandLineLimit, $"{commandLine.Length} characters" );
		}
	}

	[TestMethod]
	public void BatchesFillUpToTheRoom()
	{
		// Arguments of 11 characters ("dir/0.dll" quoted) and the spaces between them
		var files = Enumerable.Range( 0, 10 ).Select( i => $"dir/{i}.dll" ).ToList();
		var batches = SignBatches.Split( files, room: 11 * 3 + 2 );

		CollectionAssert.AreEqual( new[] { 3, 3, 3, 1 }, batches.Select( b => b.Count ).ToArray() );
		Assert.AreEqual( 11 * 3 + 2, SignBatches.Arguments( batches[0] ).Length );
	}

	[TestMethod]
	public void NoFilesNoBatches()
	{
		Assert.AreEqual( 0, SignBatches.Split( [], 100 ).Count );
	}

	[TestMethod]
	public void AFileTooLongForAnyCommandLineIsRefused()
	{
		Assert.ThrowsException<ArgumentException>( () => SignBatches.Split( ["short.dll", new string( 'x', 200 )], room: 100 ) );
	}
}
