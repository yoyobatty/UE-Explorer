using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.VisualBasic.FileIO;
using UELib;
using UELib.Branch;
using UELib.Core;
using UELib.Flags;

namespace UEExplorer
{
    internal static class ExportHelpers
    {
        private const string ExportedDir = "Exported";
        private const string ClassesDir = "Classes";

        public static readonly string PackageExportPath = Path.Combine( Program.s_appDataDir, ExportedDir );

        public static string InitializeExportDirectory( this UnrealPackage package )
        {
            var exportPath = Path.Combine( PackageExportPath, package.PackageName );
            if( Directory.Exists( exportPath ) )
            {
                var files = Directory.GetFiles( exportPath );
                foreach( var file in files )
                {
                    File.Delete( file );
                }			
            }
            var classPath = Path.Combine( exportPath, ClassesDir );
            // Another game can have a package with the same name, don't mix up their classes.
            // Goes to the recycle bin because someone may have worked on the old ones.
            if( Directory.Exists( classPath ) && Directory.EnumerateFileSystemEntries( classPath ).Any() )
            {
                FileSystem.DeleteDirectory( classPath, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin );
            }
            Directory.CreateDirectory( classPath );
            return classPath;
        }

        /// <summary>
        /// The compilers want ANSI. They read UTF-16 too, so use that if ANSI doesn't have all of the characters.
        /// </summary>
        public static void WriteCode( string path, string text )
        {
            bool isAnsi = UnrealEncoding.ANSI.GetString( UnrealEncoding.ANSI.GetBytes( text ) ) == text;
            File.WriteAllText( path, text, isAnsi ? UnrealEncoding.ANSI : Encoding.Unicode );
        }

        public static void CreateUPKGFile( this UnrealPackage package, string exportPath )
        {
            string[] upkgContent = {
                "[Flags]",
                "AllowDownload=" + package.Summary.PackageFlags.HasFlag(PackageFlag.AllowDownload),
                "ClientOptional=" + package.Summary.PackageFlags.HasFlag(PackageFlag.ClientOptional),
                "ServerSideOnly=" + package.Summary.PackageFlags.HasFlag(PackageFlag.ServerSideOnly)
            };

            File.WriteAllLines( 
                Path.Combine( exportPath, package.PackageName ) + UnrealExtensions.UnrealFlagsExt, 
                upkgContent 
            );
        }

        /// <summary>
        /// Loads the natives table, and lets the decompiler look into the other packages of the game.
        /// Call this before the package is initialized.
        /// </summary>
        public static void PrepareForDecompiling( this UnrealPackage package )
        {
            string ntlPath = Path.Combine( Application.StartupPath, "Native Tables",
                Program.Options.NTLPath + NativesTablePackage.Extension );
            if( File.Exists( ntlPath ) )
            {
                using var ntlFileStream = File.Open( ntlPath, FileMode.Open, FileAccess.Read, FileShare.Read );
                package.NTLPackage = new NativesTablePackage();
                package.NTLPackage.Deserialize( ntlFileStream );
            }

            package.ImportLinker = new UnrealImportLinker( package );
        }

        /// <summary>
        /// The original source code. The compiler leaves out the defaultproperties, so those get decompiled.
        /// </summary>
        public static string GetSourceText( this UStruct uStruct )
        {
            string text = uStruct.ScriptText.Decompile();
            if( uStruct is not UClass uClass
                || Regex.IsMatch( text, @"^\s*defaultproperties\b", RegexOptions.IgnoreCase | RegexOptions.Multiline ) )
            {
                return text;
            }

            UDecompilingState.ResetTabs();
            return text.TrimEnd() + "\r\n" + uClass.FormatDefaultProperties() + "\r\n";
        }

        /// <summary>
        /// Some packages come without their source, all that is left then is an empty text or a comment.
        /// </summary>
        public static bool HasSourceText( this UClass uClass )
        {
            return uClass.ExportTable != null
                   && uClass.ScriptText?.Decompile() is { } text
                   && Regex.IsMatch( text, $@"^[^/\r\n]*\b(class|interface)\s+{Regex.Escape( uClass.Name )}\b", RegexOptions.IgnoreCase | RegexOptions.Multiline );
        }

        /// <summary>
        /// What to show for an object. That's the original source of a class if there is any, or else the decompiled code.
        /// </summary>
        public static string GetDisplayText( this IUnrealDecompilable target, out bool isSource )
        {
            var uClass = target as UClass ?? (target as IDecompilableObject)?.Object as UClass;
            isSource = Program.Options.bShowOriginalSource && uClass?.HasSourceText() == true;

            return isSource
                ? uClass.GetSourceText()
                : target.Decompile();
        }

        public static string ExportPackageClasses( this UnrealPackage package, bool exportScripts = false )
        {
            Program.LoadConfig();
            string exportPath = package.InitializeExportDirectory();

            // UE2 packages can have empty exports, those show up as a class named None.
            foreach( UClass uClass in package.Objects.Where( o => o is UClass && o.ExportTable != null && o.Name != "None" ) )
            {
                try
                {
                    string exportContent = exportScripts && uClass.HasSourceText()
                        ? uClass.GetSourceText()
                        : uClass.Decompile();

                    WriteCode( Path.Combine( exportPath, uClass.Name ) + UnrealExtensions.UnrealCodeExt, exportContent );
                }
                catch( Exception e )
                {
                    Console.WriteLine( "Couldn't decompile object " + uClass + "\r\n" + e );
                }
            }
            package.CreateUPKGFile( exportPath );
            return exportPath;
        }
    }
}
