#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace NetCheck
{
    /// <summary>Finds and reads .uc files. A class is only read when something asks for it.</summary>
    public class ScriptLibrary
    {
        private readonly Dictionary<string, string> _Files = new Dictionary<string, string>();
        private readonly Dictionary<string, ScriptClass> _Read = new Dictionary<string, ScriptClass>( StringComparer.OrdinalIgnoreCase );
        private readonly Dictionary<string, string> _Texts = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
        private readonly HashSet<string> _Roots = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

        /// <summary>Uses this text instead of what's on the disk.</summary>
        public void Replace( string path, string text ) => _Texts[Path.GetFullPath( path )] = text;

        /// <param name="package">Null if it can be in any of them.</param>
        public ScriptClass Find( string package, string name ) => _Files.TryGetValue( package == null ? name : package + "." + name, out string path ) ? Read( path ) : null;

        private ScriptClass Read( string path )
        {
            if( _Read.TryGetValue( path, out var c ) ) return c;
            if( !_Texts.TryGetValue( path, out string text ) )
            {
                byte[] bytes = File.ReadAllBytes( path );
                bool isWide = bytes.Length > 1 && bytes[0] == 0xFF && bytes[1] == 0xFE;
                text = isWide ? Encoding.Unicode.GetString( bytes ) : Decode( bytes );
            }
            return _Read[path] = new ScriptClass( text, path, PackageOf( path ) );
        }

        // Editors show an umlaut in a UTF-8 file as one letter, and then the columns have to count it as one too
        private static string Decode( byte[] bytes )
        {
            try
            {
                return new UTF8Encoding( false, true ).GetString( bytes ).TrimStart( '\uFEFF' );
            }
            catch( DecoderFallbackException )
            {
                return Encoding.GetEncoding( 28591 ).GetString( bytes );
            }
        }

        private static string PackageOf( string path ) => Path.GetFileName( Path.GetDirectoryName( Path.GetDirectoryName( path ) ) ?? "" );

        private static IEnumerable<string> PackagesIn( string folder )
        {
            if( Path.GetFileName( folder.TrimEnd( '\\', '/' ) ).Equals( "Classes", StringComparison.OrdinalIgnoreCase ) ) return new[] { folder };
            string own = Path.Combine( folder, "Classes" );
            if( Directory.Exists( own ) ) return new[] { own };
            return Directory.GetDirectories( folder ).Select( x => Path.Combine( x, "Classes" ) ).Where( Directory.Exists );
        }

        private void AddFolder( string folder )
        {
            folder = Path.GetFullPath( folder );
            if( !_Roots.Add( folder ) || !Directory.Exists( folder ) ) return;
            foreach( string file in PackagesIn( folder ).SelectMany( x => Directory.GetFiles( x, "*.uc" ) ) )
            {
                string name = Path.GetFileNameWithoutExtension( file ).ToLowerInvariant();
                if( !_Files.ContainsKey( name ) ) _Files[name] = file;
                name = PackageOf( file ).ToLowerInvariant() + "." + name;
                if( !_Files.ContainsKey( name ) ) _Files[name] = file;
            }
        }

        public void Open( IEnumerable<string> paths, IEnumerable<string> bases, IEnumerable<string> with, out List<ScriptClass> all, out List<ScriptClass> report )
        {
            var wanted = new List<string>();
            var together = new List<string>();
            foreach( string path in paths.Select( Path.GetFullPath ) )
            {
                if( Directory.Exists( path ) )
                {
                    var files = PackagesIn( path ).SelectMany( x => Directory.GetFiles( x, "*.uc" ) ).ToList();
                    if( files.Count == 0 ) throw new IOException( "No Classes folder with .uc files in " + path );
                    wanted.AddRange( files );
                    together.AddRange( files );
                    AddFolder( path );
                }
                else if( File.Exists( path ) || _Texts.ContainsKey( path ) )
                {
                    string folder = Path.GetDirectoryName( path );
                    wanted.Add( path );
                    together.Add( path );
                    if( Directory.Exists( folder ) ) together.AddRange( Directory.GetFiles( folder, "*.uc" ) );
                    _Files[Path.GetFileNameWithoutExtension( path ).ToLowerInvariant()] = path;
                    AddFolder( folder );
                }
                else throw new IOException( "Can't find " + path );
            }
            foreach( string folder in with.Select( Path.GetFullPath ).Where( Directory.Exists ) )
            {
                together.AddRange( PackagesIn( folder ).SelectMany( x => Directory.GetFiles( x, "*.uc" ) ) );
                AddFolder( folder );
            }
            foreach( string folder in bases ) AddFolder( folder );
            // The parents are often in the packages next to this one, and for a mod folder one level up from there
            foreach( string path in wanted.ToList() )
            {
                string root = Path.GetDirectoryName( Path.GetDirectoryName( Path.GetDirectoryName( path ) ) );
                if( root == null ) continue;
                AddFolder( root );
                root = Path.GetDirectoryName( root );
                if( root != null ) AddFolder( root );
            }
            report = wanted.Distinct( StringComparer.OrdinalIgnoreCase ).Select( Read ).ToList();
            all = together.Distinct( StringComparer.OrdinalIgnoreCase ).Select( Read ).ToList();
        }
    }
}
