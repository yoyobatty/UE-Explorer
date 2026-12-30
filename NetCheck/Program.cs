#nullable disable
// netcheck: finds UnrealScript that works offline but not online. See the README next to this.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace NetCheck
{
    public static class Program
    {
        private const string Usage = @"netcheck FILE.uc | FOLDER ... [--base FOLDER]... [--with FOLDER]... [--rule NAME]... [--code | --only-code] [--json] [--no-hints]
netcheck FILE.uc --explain CLASS.NAME     who gets to every line that uses this variable or calls this function
netcheck --log GAME.log [--packages FOLDER]... [--base FOLDER]... [--json]     the source lines of the warnings in a log
netcheck --source PACKAGE.u CLASS         the source of a class that's in the package
netcheck --stdin FILE.uc [--base FOLDER]... [--with FOLDER]... [--json]     the text of FILE comes from stdin, for editors

FOLDER has Package\Classes\*.uc in it, or is a package itself. --base folders are read for parent classes only.
--with folders are read completely, because the code in there may use the checked classes. They aren't reported on.
--code also finds mistakes that have nothing to do with replication, --only-code finds just those.
A file is checked together with the rest of its package.";

        private static int Main( string[] args )
        {
            var paths = new List<string>();
            var bases = new List<string>();
            var with = new List<string>();
            var rules = new HashSet<string>();
            bool json = false, hints = true, net = true, code = false;
            string stdin = null, log = null;
            var packages = new List<string>();
            var explain = new List<string>();
            // For tests: --replace FILE OTHER reads OTHER in place of FILE
            var replace = new List<(string Path, string Other)>();
            for( int i = 0; i < args.Length; ++i )
            {
                if( args[i] == "--base" && i + 1 < args.Length ) bases.Add( args[++i] );
                else if( args[i] == "--with" && i + 1 < args.Length ) with.Add( args[++i] );
                else if( args[i] == "--rule" && i + 1 < args.Length ) rules.Add( args[++i] );
                else if( args[i] == "--stdin" && i + 1 < args.Length ) paths.Add( stdin = args[++i] );
                else if( args[i] == "--replace" && i + 2 < args.Length ) replace.Add( (args[++i], args[++i]) );
                else if( args[i] == "--explain" && i + 1 < args.Length ) explain.Add( args[++i] );
                else if( args[i] == "--log" && i + 1 < args.Length ) log = args[++i];
                else if( args[i] == "--packages" && i + 1 < args.Length ) packages.Add( args[++i] );
                else if( args[i] == "--source" && i + 2 < args.Length ) return ShowSource( args[++i], args[++i] );
                else if( args[i] == "--json" ) json = true;
                else if( args[i] == "--code" ) code = true;
                else if( args[i] == "--only-code" ) { code = true; net = false; }
                else if( args[i] == "--no-hints" ) hints = false;
                else if( args[i].StartsWith( "-" ) ) { Console.Error.WriteLine( Usage ); return 2; }
                else paths.Add( args[i] );
            }
            if( paths.Count == 0 && log == null ) { Console.Error.WriteLine( Usage ); return 2; }

            Console.OutputEncoding = new UTF8Encoding( false );
            try
            {
                if( log != null ) return RunLog( log, packages, bases, json );
                return Run( paths, bases, with, rules, replace, explain, stdin, json, hints, net, code );
            }
            catch( Exception e )
            {
                // The full story only when it's not about a file, that one is a bug in here
                Console.Error.WriteLine( e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is NotSupportedException ? e.Message : e.ToString() );
                return 2;
            }
        }

        private static int Run( List<string> paths, List<string> bases, List<string> with, HashSet<string> rules, List<(string Path, string Other)> replace, List<string> explain, string stdin, bool json, bool hints, bool net, bool code )
        {
            var watch = Stopwatch.StartNew();
            var library = new ScriptLibrary();
            foreach( var (path, other) in replace ) library.Replace( path, File.ReadAllText( other, Encoding.GetEncoding( 28591 ) ) );
            if( stdin != null )
            {
                using( var reader = new StreamReader( Console.OpenStandardInput(), new UTF8Encoding( false ) ) )
                {
                    library.Replace( stdin, reader.ReadToEnd() );
                }
            }
            foreach( string folder in bases.Concat( with ).Where( x => !Directory.Exists( x ) ) ) Console.Error.WriteLine( "No folder " + folder );
            foreach( string rule in rules.Where( x => !Finding.Rules.Contains( x ) ) ) Console.Error.WriteLine( $"No rule {rule}. There are: {string.Join( ", ", Finding.Rules )}" );
            library.Open( paths, bases.Where( Directory.Exists ), with.Where( Directory.Exists ), out var all, out var report );
            var checker = new NetChecker( library.Find );
            var checkedOnes = net || explain.Count > 0 ? checker.Check( all, new HashSet<ScriptClass>( report ) ) : new List<Finding>();
            if( code ) checkedOnes = checkedOnes.Concat( checker.CheckCode( report ) ).OrderBy( f => f.Class.Path ).ThenBy( f => f.Pos ).ToList();
            if( explain.Count > 0 )
            {
                foreach( string what in explain )
                {
                    var parts = what.Split( '.' );
                    var lines = parts.Length == 2 ? checker.Explain( parts[0], parts[1] ).ToList() : new List<string>();
                    Console.WriteLine( lines.Count > 0 ? string.Join( "\n", lines ) : $"No {what} in there. It's --explain CLASS.NAME, with the class that has the var or function." );
                }
                return 0;
            }
            if( checker.MissingParents.Count > 0 )
            {
                Console.Error.WriteLine( $"Couldn't find {string.Join( ", ", checker.MissingParents )}. Without the parents of a class some problems won't show, add their folder with --base." );
            }
            var findings = checkedOnes.Where( f => (rules.Count == 0 || rules.Contains( f.Rule )) && (hints || f.Severity != Severity.Hint) ).ToList();
            if( json ) Console.WriteLine( ToJson( findings ) );
            else
            {
                foreach( var f in findings )
                {
                    Console.WriteLine( $"{f.Class.Path}({f.Line}): {f.Severity.ToString().ToLowerInvariant()} {f.Rule}: {f.Message}\n    Fix: {f.Fix}" );
                }
                Console.WriteLine( $"{findings.Count} found in {report.Count} classes ({all.Count} read) in {watch.Elapsed.TotalSeconds:0.0} s. "
                    + string.Join( ", ", findings.GroupBy( f => f.Rule + (f.Severity == Severity.Hint ? " (hint)" : "") ).OrderByDescending( g => g.Count() ).Select( g => g.Key + " " + g.Count() ) ) );
            }
            return findings.Any( f => f.Severity != Severity.Hint ) ? 1 : 0;
        }

        private static int ShowSource( string package, string className )
        {
            string text = null;
            try { text = new PackageFile( package ).SourceOf( className ); }
            catch( Exception e ) { Console.Error.WriteLine( e.Message ); return 2; }
            if( text == null ) { Console.Error.WriteLine( $"{package} has no source of {className}." ); return 1; }
            using( var output = new StreamWriter( Console.OpenStandardOutput(), new UTF8Encoding( false ) ) ) output.Write( text );
            return 0;
        }

        private static int RunLog( string log, List<string> packages, List<string> bases, bool json )
        {
            var lines = LogReader.ReadLines( log );
            var folders = packages.Concat( LogReader.FoldersOf( log, lines ) ).ToList();
            var reader = new LogReader( folders, bases );
            var warnings = LogReader.Collect( lines );
            foreach( var w in warnings ) reader.Explain( w );
            var others = LogReader.Others( lines );
            if( json )
            {
                Console.WriteLine( "{\"warnings\":[" + string.Join( ",\n", warnings.Select( w =>
                    $"{{\"count\":{w.Count},\"message\":{Quote( w.Example )},\"text\":{Quote( w.Text )},\"function\":{Quote( w.Function )},\"offset\":{w.Offset},\"problem\":{Quote( w.Problem )},"
                    + $"\"file\":{Quote( w.File )},\"package\":{Quote( w.Package )},\"class\":{Quote( w.Class )},\"line\":{w.Line},\"others\":[{string.Join( ",", w.Others )}],\"code\":{Quote( w.SourceLine )},"
                    + $"\"statement\":{Quote( w.Statement )},\"objects\":[{string.Join( ",", w.Objects.OrderByDescending( o => o.Value ).Take( 3 ).Select( o => Quote( o.Key ) ) )}]}}" ) )
                    + "],\"others\":[" + string.Join( ",\n", others.Select( o => $"{{\"count\":{o.Count},\"text\":{Quote( o.Text )}}}" ) ) + "]}" );
                return 0;
            }
            foreach( var w in warnings )
            {
                Console.WriteLine( $"{w.Count} x {w.Text}" );
                if( w.Problem != "" ) Console.WriteLine( $"    {w.Function}: {w.Problem}" );
                else
                {
                    Console.WriteLine( $"    {(w.File != "" ? w.File : $"{Path.GetFileName( w.Package )}, {w.Class}.uc")}({w.Line}): {w.SourceLine}" );
                    if( w.Others.Count > 0 ) Console.WriteLine( $"    It could also be line {string.Join( ", ", w.Others )}." );
                }
            }
            foreach( var (text, count) in others ) Console.WriteLine( $"{count} x {text}" );
            Console.WriteLine( $"{warnings.Sum( w => w.Count )} warnings at {warnings.Count} places." );
            return 0;
        }

        private static string Quote( string s )
        {
            var b = new StringBuilder( "\"" );
            foreach( char c in s )
            {
                if( c == '"' || c == '\\' ) b.Append( '\\' ).Append( c );
                else if( c < ' ' ) b.Append( "\\u" ).Append( ((int)c).ToString( "x4" ) );
                else b.Append( c );
            }
            return b.Append( '"' ).ToString();
        }

        private static string Where( ScriptClass c, int pos )
        {
            int line = c.LineOf( pos );
            int column = pos - (c.Source.LastIndexOfAny( new[] { '\n', '\r' }, Math.Max( 0, pos - 1 ) ) + 1);
            return $"\"file\":{Quote( c.Path )},\"line\":{line},\"column\":{column}";
        }

        private static string ToJson( IEnumerable<Finding> findings ) => "[" + string.Join( ",\n", findings.Select( f =>
            $"{{\"rule\":{Quote( f.Rule )},\"severity\":{Quote( f.Severity.ToString().ToLowerInvariant() )},{Where( f.Class, f.Pos )},\"length\":{f.Length},"
            + $"\"name\":{Quote( f.Class.Source.Substring( f.Pos, f.Length ) )},\"canReplicate\":{(f.CanReplicate ? "true" : "false")},\"message\":{Quote( f.Message )},\"fix\":{Quote( f.Fix )},\"related\":["
            + string.Join( ",", f.Related.Select( r => $"{{{Where( r.Class, r.Pos )},\"message\":{Quote( r.Text )}}}" ) ) + "]}" ) ) + "]";
    }
}
