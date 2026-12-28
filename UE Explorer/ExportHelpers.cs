using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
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
                    File.Delete( exportPath + file );
                }			
            }
            var classPath = Path.Combine( exportPath, ClassesDir );
            Directory.CreateDirectory( classPath );
            return classPath;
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

            // Only tested with UE1 and UE2 games.
            if( package.Version < (uint)PackageObjectLegacyVersion.UE3 )
            {
                package.ImportLinker = new UnrealImportLinker( package );
            }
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

        public static string ExportPackageClasses( this UnrealPackage package, bool exportScripts = false )
        {
            Program.LoadConfig();
            string exportPath = package.InitializeExportDirectory();

            // UE2 packages can have empty exports, those show up as a class named None.
            foreach( UClass uClass in package.Objects.Where( o => o is UClass && o.ExportTable != null && o.Name != "None" ) )
            {
                try
                {
                    string exportContent = exportScripts && uClass.ScriptText != null
                        ? uClass.GetSourceText()
                        : uClass.Decompile();

                    File.WriteAllText(
                        Path.Combine( exportPath, uClass.Name ) + UnrealExtensions.UnrealCodeExt,
                        exportContent,
                        UnrealEncoding.ANSI
                    );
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
