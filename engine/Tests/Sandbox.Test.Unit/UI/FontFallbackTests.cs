using System;
using System.IO;
using System.Reflection;
using SkiaSharp;
using Topten.RichTextKit;

namespace UITests;

[TestClass]
[DoNotParallelize]
public class FontFallbackTests
{
	private sealed class StubCharacterMatcher : ICharacterMatcher
	{
		public SKTypeface MatchCharacter( string familyName, int weight, int width, SKFontStyleSlant slant, string[] bcp47, int character ) => null;
	}

	[TestMethod]
	public void SettingCustomCharacterMatcherDoesNotInitializeDefaultMatcher()
	{
		var field = typeof( FontFallback ).GetField( "_characterMatcher", BindingFlags.Static | BindingFlags.NonPublic );
		Assert.IsNotNull( field );

		var previous = field.GetValue( null );
		try
		{
			field.SetValue( null, null );
			Assert.IsNull( field.GetValue( null ) );

			var custom = new StubCharacterMatcher();
			FontFallback.CharacterMatcher = custom;

			Assert.AreSame( custom, field.GetValue( null ) );
			Assert.AreSame( custom, FontFallback.CharacterMatcher );
		}
		finally
		{
			field.SetValue( null, previous );
		}
	}

	[TestMethod]
	public void EngineFontLoaderSkipsLoadingOnDedicatedServer()
	{
		var dedicatedProp = typeof( Application ).GetProperty( nameof( Application.IsDedicatedServer ), BindingFlags.Static | BindingFlags.Public );
		Assert.IsNotNull( dedicatedProp );

		var previousDedicated = Application.IsDedicatedServer;
		var fs = new MemoryFileSystem();
		fs.CreateDirectory( "/fonts" );

		using ( var resource = typeof( FontFallbackTests ).Assembly.GetManifestResourceStream( "Roboto-Regular.ttf" ) )
		{
			Assert.IsNotNull( resource );
			using var ms = new MemoryStream();
			resource.CopyTo( ms );
			fs.WriteAllBytes( "/fonts/Roboto-Regular.ttf", ms.ToArray() );
		}

		var fonts = new FontManager();
		var watchersField = typeof( FontManager ).GetField( "_watchers", BindingFlags.Instance | BindingFlags.NonPublic );
		Assert.IsNotNull( watchersField );

		try
		{
			dedicatedProp.SetValue( null, true );
			fonts.LoadAll( fs );

			Assert.AreEqual( 0, fonts.FontFamilies.Count(), "Dedicated server should not load fonts." );
			var watchers = (System.Collections.ICollection)watchersField.GetValue( fonts );
			Assert.AreEqual( 0, watchers.Count, "Dedicated server should not register font file watchers." );

			dedicatedProp.SetValue( null, false );
			fonts.LoadAll( fs );

			CollectionAssert.Contains( fonts.FontFamilies.ToArray(), "Roboto" );
		}
		finally
		{
			dedicatedProp.SetValue( null, previousDedicated );
			fonts.Clear( true );
			fs.Dispose();
		}
	}

	[TestMethod]
	public void LinuxSkiaDependencyHintReportsMissingFontconfig()
	{
		var missingSkia = DLLImportResolver.GetMissingLinuxDependencyHint( "libSkiaSharp", _ => false );
		Assert.IsNotNull( missingSkia );
		StringAssert.Contains( missingSkia, "libfontconfig.so.1" );
		StringAssert.Contains( missingSkia, "libfontconfig1" );

		var missingShortName = DLLImportResolver.GetMissingLinuxDependencyHint( "SkiaSharp", _ => false );
		Assert.AreEqual( missingSkia, missingShortName );

		Assert.IsNull( DLLImportResolver.GetMissingLinuxDependencyHint( "libSkiaSharp", _ => true ) );
		Assert.IsNull( DLLImportResolver.GetMissingLinuxDependencyHint( "tier0", _ => false ) );
	}
}
