#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace NetCheck
{
    /// <summary>A single code location the log warns about</summary>
    public sealed class LogWarning
    {
        public string Function, Example, Kind;
        public int Offset, Count;
        public readonly Dictionary<string, int> Objects = new Dictionary<string, int>();

        /// <summary>Reason why we could not find the line, or empty</summary>
        public string Problem = "";
        /// <summary>Description of the warning</summary>
        public string Text = "";
        /// <summary>Path of the .uc file. Empty if we don't have the file or if the line is no longer in there. In that case, Line refers to the source inside the package.</summary>
        public string File = "";
        public string Package = "", Class = "", SourceLine = "", Statement = "";
        public int Line;
        /// <summary>Other lines that match</summary>
        public List<int> Others = new List<int>();
    }

    /// <summary>
    /// Finds the source line for each script warning in a game log. The log only contains the function name and the bytecode offset:
    /// ScriptWarning: xPawn DM-Rankin.xPawn0 (Function XGame.xPawn.Tick:01A4) Accessed None 'Weapon'
    /// Tools/ScriptWhere in the UT2004 repo does the same in Python. The tests compare both.
    /// </summary>
    public sealed class LogReader
    {
        private static readonly Regex Warning = new Regex( @"(\S+) (\S+) \((Function|State) ([\w.]+):([0-9A-Fa-f]{4,})\) (.*)$" );
        private static readonly Encoding Latin1 = Encoding.GetEncoding( 28591 );
        private readonly List<string> _PackageFolders, _SourceFolders;
        private readonly Dictionary<string, PackageFile> _Packages = new Dictionary<string, PackageFile>( StringComparer.OrdinalIgnoreCase );
        private readonly Dictionary<string, string> _Problems = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
        private readonly Dictionary<string, string> _Sources = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
        private Dictionary<int, (string, uint)> _Natives;

        public LogReader( IEnumerable<string> packageFolders, IEnumerable<string> sourceFolders )
        {
            _PackageFolders = packageFolders.ToList();
            _SourceFolders = sourceFolders.ToList();
        }

        public static List<string> ReadLines( string path )
        {
            // The game might still be writing to this file
            using( var stream = new FileStream( path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete ) )
            using( var reader = new StreamReader( stream, Latin1, true ) )
            {
                return reader.ReadToEnd().Split( '\n' ).Select( l => l.TrimEnd( '\r' ) ).ToList();
            }
        }

        /// <summary>Returns the System folders used by the game that wrote this log</summary>
        public static List<string> FoldersOf( string log, List<string> lines )
        {
            var folders = new List<string>();
            string own = Path.GetDirectoryName( Path.GetFullPath( log ) );
            folders.Add( own );
            foreach( string line in lines.Take( 200 ) )
            {
                var m = Regex.Match( line, @"Base directory: (.+?)\s*$" );
                if( m.Success ) folders.Add( m.Groups[1].Value );
            }
            foreach( string folder in folders.ToList() )
            {
                string above = Path.GetDirectoryName( folder.TrimEnd( '\\', '/' ) );
                if( above == null ) continue;
                folders.Add( Path.Combine( above, "System" ) );
                string game = Path.GetDirectoryName( above );
                if( game != null ) folders.Add( Path.Combine( game, "System" ) );
            }
            folders = folders.Where( Directory.Exists ).ToList();
            // Packages in the mod folder take precedence when running with -mod=
            foreach( string line in lines.Take( 200 ) )
            {
                var m = Regex.Match( line, @"Ini:\s*(\.\.[\\/][^\s\\/]+[\\/]System)[\\/]", RegexOptions.IgnoreCase );
                if( m.Success ) folders = folders.Select( f => Path.GetFullPath( Path.Combine( f, m.Groups[1].Value ) ) ).Concat( folders ).ToList();
            }
            return folders.Select( f => f.TrimEnd( '\\', '/' ) ).Where( Directory.Exists ).Distinct( StringComparer.OrdinalIgnoreCase ).ToList();
        }

        public static List<LogWarning> Collect( List<string> lines )
        {
            var found = new Dictionary<string, LogWarning>();
            var order = new List<LogWarning>();
            foreach( string line in lines )
            {
                var m = Warning.Match( line );
                if( !m.Success ) continue;
                string message = m.Groups[6].Value.Trim();
                // Merge warnings from different instances of the same class
                string actor = m.Groups[1].Value.Split( '#' )[0];
                if( message.StartsWith( actor + " " ) ) message = message.Substring( actor.Length + 1 );
                string key = $"{m.Groups[4].Value}:{m.Groups[5].Value} {Regex.Replace( message, @"\(-?\d+/\d+\)", "" )}";
                if( !found.TryGetValue( key, out var w ) )
                {
                    order.Add( found[key] = w = new LogWarning { Function = m.Groups[4].Value, Kind = m.Groups[3].Value, Offset = Convert.ToInt32( m.Groups[5].Value, 16 ), Example = message } );
                }
                ++w.Count;
                w.Objects[actor] = w.Objects.TryGetValue( actor, out int n ) ? n + 1 : 1;
            }
            return order.OrderByDescending( w => w.Count ).ToList();
        }

        /// <summary>Collects log lines without a code location, e.g. missing files and critical errors</summary>
        public static List<(string Text, int Count)> Others( List<string> lines )
        {
            var found = new Dictionary<string, (string First, int Count)>();
            var order = new List<string>();
            foreach( string line in lines )
            {
                var m = Regex.Match( line, @"^(?:Warning: Failed to load (?<what>.+?): (?<why>.+)|Critical: (?!Windows GetLastError|appError)(?<why>.+))$" );
                if( !m.Success || Warning.IsMatch( line ) ) continue;
                // A missing file also triggers errors for everything that depends on it
                string why = m.Groups["why"].Value.Trim(), what = m.Groups["what"].Value.Trim( '\'', ' ' );
                if( why.Length == 0 ) continue;
                if( !found.TryGetValue( why, out var entry ) ) { order.Add( why ); entry = (what, 0); }
                // Drop the duplicated package name in "Failed to load 'HEVSuit': Can't find file for package 'HEVSuit'"
                if( entry.First.Length == 0 || why.IndexOf( entry.First, StringComparison.OrdinalIgnoreCase ) >= 0 ) entry.First = what;
                found[why] = (entry.First, entry.Count + 1);
            }
            return order.Select( why => (found[why].First.Length == 0 || why.IndexOf( found[why].First, StringComparison.OrdinalIgnoreCase ) >= 0 ? why : $"{why}, needed by {found[why].First}", found[why].Count) ).ToList();
        }

        private PackageFile Package( string name )
        {
            if( _Packages.TryGetValue( name, out var p ) ) return p;
            foreach( string folder in _PackageFolders )
            {
                string path = Path.Combine( folder, name + ".u" );
                if( !File.Exists( path ) ) continue;
                try { return _Packages[name] = new PackageFile( path ); }
                catch( Exception e ) when( IsBroken( e ) ) { _Problems[name] = e is InvalidDataException ? e.Message : $"{path} can't be read."; }
                break;
            }
            return _Packages[name] = null;
        }

        private static bool IsBroken( Exception e ) => e is InvalidDataException || e is IndexOutOfRangeException || e is ArgumentException || e is IOException || e is UnauthorizedAccessException || e is OverflowException;

        private (string, uint) Native( int number )
        {
            if( _Natives == null )
            {
                _Natives = new Dictionary<int, (string, uint)>();
                foreach( string name in new[] { "Core", "Engine", "Fire", "IpDrv", "UWeb", "Editor", "XGame", "XInterface", "GamePlay", "UnrealGame", "Onslaught", "XWeapons", "XEffects", "ROEngine", "KFMod" } )
                {
                    var p = Package( name );
                    if( p == null ) continue;
                    foreach( var e in p.Exports.Where( e => e.Size > 0 && p.ClassOf( e ) == "Function" ) )
                    {
                        try
                        {
                            var code = new CompiledCode( p, e );
                            if( code.NativeIndex != 0 && !_Natives.ContainsKey( code.NativeIndex ) ) _Natives[code.NativeIndex] = (code.Friendly, code.Flags);
                        }
                        catch( Exception x ) when( IsBroken( x ) ) { }
                    }
                }
            }
            return _Natives.TryGetValue( number, out var native ) ? native : ("native" + number, 0);
        }

        /// <summary>Returns the source embedded in the package</summary>
        public string SourceOf( string package, string className )
        {
            string key = package + "." + className;
            if( _Sources.TryGetValue( key, out string text ) ) return text;
            try { text = Package( package )?.SourceOf( className ); }
            catch( Exception e ) when( IsBroken( e ) ) { text = null; }
            return _Sources[key] = text;
        }

        private string FileOf( string package, string className )
        {
            var roots = _SourceFolders.Concat( _PackageFolders.Select( Path.GetDirectoryName ).Where( f => f != null ) );
            foreach( string root in roots )
            {
                string path = Path.Combine( root, package, "Classes", className + ".uc" );
                if( File.Exists( path ) ) return Path.GetFullPath( path );
                // The folder might be the package folder itself
                path = Path.Combine( root, "Classes", className + ".uc" );
                if( Path.GetFileName( root.TrimEnd( '\\', '/' ) ).Equals( package, StringComparison.OrdinalIgnoreCase ) && File.Exists( path ) ) return Path.GetFullPath( path );
            }
            return null;
        }

        public void Explain( LogWarning w )
        {
            w.Text = w.Example;
            var parts = w.Function.Split( '.' );
            if( parts.Length < 2 ) { w.Problem = "The log doesn't say which function it was."; return; }
            var package = Package( parts[0] );
            w.Class = parts[1];
            if( package == null )
            {
                w.Problem = _Problems.TryGetValue( parts[0], out string why ) ? why : $"There's no {parts[0]}.u next to the log.";
                return;
            }
            w.Package = package.Path;
            var export = package.Find( string.Join( ".", parts.Skip( 1 ) ) );
            string otherBuild = $"This {parts[0]}.u isn't the one that the log is from, it has changed since.";
            if( export == null || export.Size == 0 ) { w.Problem = otherBuild; return; }
            CompiledCode code;
            try { code = new CompiledCode( package, export ); }
            catch( Exception e ) when( IsBroken( e ) ) { w.Problem = $"The code of {w.Function} can't be read."; return; }

            var hit = Locate( code, w.Offset, w.Example );
            if( hit == null || hit.IsOtherBuild ) { w.Problem = otherBuild; return; }
            w.Statement = hit.Statement;
            w.Text = Describe( w.Example, hit );

            string text = SourceOf( parts[0], parts[1] ), file = FileOf( parts[0], parts[1] );
            string disk = file == null ? null : File.ReadAllText( file, Latin1 );
            // There is no source in the package, so we can only use the file if the package was built from it
            text ??= disk;
            if( text == null ) { w.Problem = $"{parts[0]}.u has no source in it, and there's no {parts[1]}.uc on this PC."; return; }
            if( !FindLine( text, code, hit, out int line, out var others ) ) { w.Problem = otherBuild; return; }
            var lines = text.Split( '\n' );
            w.SourceLine = lines[line - 1].Trim();
            w.Line = line;
            w.Others = others;
            if( disk == null ) return;
            var now = disk.Split( '\n' );
            int moved = SameLine( lines, now, line );
            if( moved == 0 ) return;
            w.File = file;
            w.Line = moved;
            w.Others = others.Select( o => SameLine( lines, now, o ) ).Where( o => o != 0 && o != moved ).Distinct().ToList();
        }

        /// <summary>Returns the current line number of a line in the compiled source, or 0. Uses the surrounding lines if there are multiple matches.</summary>
        private static int SameLine( string[] built, string[] now, int line )
        {
            string wanted = built[line - 1].Trim();
            int best = 0, bestScore = -1;
            for( int i = 0; i < now.Length; ++i )
            {
                if( now[i].Trim() != wanted ) continue;
                int score = 0;
                for( int step = 1; step <= 8; ++step )
                {
                    if( line - 1 - step >= 0 && i - step >= 0 && built[line - 1 - step].Trim() == now[i - step].Trim() ) ++score;
                    if( line - 1 + step < built.Length && i + step < now.Length && built[line - 1 + step].Trim() == now[i + step].Trim() ) ++score;
                }
                if( score > bestScore || score == bestScore && Math.Abs( i + 1 - line ) < Math.Abs( best - line ) ) { best = i + 1; bestScore = score; }
            }
            return best;
        }

        private sealed class Hit
        {
            public string Kind, Statement, Shown, Key, OtherKey;
            public int Nth, Count, OtherNth, OtherCount;
            public bool IsOtherBuild, FromCall, OtherHasDot;
        }

        private static string Describe( string message, Hit hit )
        {
            if( hit.Kind == "none" ) return hit.FromCall ? $"{hit.Shown} gives None here." : $"{hit.Shown} is None here.";
            var m = Regex.Match( message, @"\((-?\d+)/(\d+)\)" );
            if( hit.Kind == "array" && m.Success )
            {
                string array = hit.Shown.Contains( "[" ) ? hit.Shown.Substring( 0, hit.Shown.LastIndexOf( '[' ) ) : hit.Shown;
                return m.Groups[2].Value == "0" ? $"{hit.Shown} asks for entry {m.Groups[1].Value}, but {array} is empty."
                    : $"{hit.Shown} asks for entry {m.Groups[1].Value}, but {array} only has 0 to {int.Parse( m.Groups[2].Value ) - 1}.";
            }
            return message;
        }

        private static bool IsContext( CodeToken t ) => t.Op == CompiledCode.Context || t.Op == CompiledCode.ClassContext;
        private static bool IsElement( CodeToken t ) => t.Op == CompiledCode.ArrayElement || t.Op == CompiledCode.DynArrayElement;

        /// <summary>Returns the name the log uses for the None reference, i.e. the last variable that was read. Null for function calls. Empty if this cannot be None.</summary>
        private static string LastRead( PackageFile p, CodeToken t )
        {
            switch( t.Op )
            {
                case CompiledCode.Local: case CompiledCode.Instance: case CompiledCode.Default: case CompiledCode.StructMember: return p.NameOf( t.Value );
                case CompiledCode.BoolVariable: case CompiledCode.MetaCast: case CompiledCode.DynamicCast: case CompiledCode.Cast: return LastRead( p, t.Kids[0] );
                case CompiledCode.Context: case CompiledCode.ClassContext: case CompiledCode.ArrayElement: case CompiledCode.DynArrayElement: return LastRead( p, t.Kids[1] );
                case CompiledCode.Native: case CompiledCode.Final: case CompiledCode.Virtual: case CompiledCode.Global: case CompiledCode.DelegateCall: return null;
                default: return "";
            }
        }

        private Hit Locate( CompiledCode code, int offset, string message )
        {
            var shown = new CodeWriter( code, Native, false );
            var marked = new CodeWriter( code, Native, true );
            var quoted = Regex.Match( message, "'([^']*)'" );
            string kind = message.StartsWith( "Accessed None" ) ? "none" : message.StartsWith( "Accessed array" ) ? "array" : "other";
            CodeToken found = null, statement = null;
            foreach( var s in code.Statements )
            {
                foreach( var t in s.All() )
                {
                    if( kind == "none" ? IsContext( t ) && t.Kids[0].To == offset : kind == "array" && IsElement( t ) && t.To == offset ) { found = t; statement = s; }
                }
            }
            var hit = new Hit { Kind = kind };
            if( found != null )
            {
                string name = LastRead( code.Package, kind == "none" ? found.Kids[0] : found );
                hit.FromCall = name == null;
                hit.IsOtherBuild = name == "" || name != null && quoted.Success && !name.Equals( quoted.Groups[1].Value, StringComparison.OrdinalIgnoreCase );
            }
            else
            {
                // None references and arrays need an exact match. For anything else, we use the smallest expression around the offset.
                if( kind != "other" ) return null;
                foreach( var s in code.Statements )
                {
                    foreach( var t in s.All() )
                    {
                        if( t.From >= offset || t.To < offset || found != null && t.To - t.From > found.To - found.From ) continue;
                        if( t.To == offset || found == null || found.To != offset ) { found = t; statement = s; }
                    }
                }
                if( found == null ) return null;
            }
            string KeyOf( CodeToken t, CodeWriter w ) => kind == "none" && IsContext( t ) ? w.Write( t.Kids[0] ) : w.Write( t );
            hit.Key = KeyOf( found, marked );
            hit.Shown = KeyOf( found, shown );
            hit.Statement = shown.Bare( statement );
            var same = code.Tokens.Where( t => (kind == "none" ? IsContext( t ) : t.Op == found.Op) && KeyOf( t, marked ) == hit.Key ).OrderBy( t => kind == "none" ? t.Kids[0].To : t.From ).ToList();
            hit.Nth = Math.Max( 0, same.IndexOf( found ) );
            hit.Count = same.Count;
            // Classes declared "within" another class can access the outer's variables directly
            if( kind == "none" && hit.Key.Equals( "Outer", StringComparison.OrdinalIgnoreCase ) )
            {
                hit.OtherKey = marked.Write( found.Kids[1] );
                var alike = code.Tokens.Where( t => t.Op == CompiledCode.Context && marked.Write( t.Kids[0] ).Equals( "Outer", StringComparison.OrdinalIgnoreCase ) && marked.Write( t.Kids[1] ) == hit.OtherKey ).OrderBy( t => t.Kids[0].To ).ToList();
                hit.OtherNth = Math.Max( 0, alike.IndexOf( found ) );
                hit.OtherCount = alike.Count;
            }
            else if( kind == "none" && hit.Key.StartsWith( "Outer.", StringComparison.OrdinalIgnoreCase ) )
            {
                hit.OtherKey = hit.Key.Substring( 6 );
                hit.OtherNth = hit.Nth;
                hit.OtherCount = hit.Count;
                hit.OtherHasDot = true;
            }
            return hit;
        }

        /// <summary>Blanks comments and strings. Offsets do not change.</summary>
        private static string Clean( string text )
        {
            var s = new StringBuilder( text );
            for( int i = 0; i < text.Length; )
            {
                char c = text[i], next = i + 1 < text.Length ? text[i + 1] : '\0';
                if( c == '/' && next == '/' ) while( i < text.Length && text[i] != '\n' ) s[i++] = ' ';
                else if( c == '/' && next == '*' )
                {
                    int end = text.IndexOf( "*/", i + 2, StringComparison.Ordinal );
                    end = end < 0 ? text.Length : end + 2;
                    for( ; i < end; ++i ) if( text[i] != '\n' ) s[i] = ' ';
                }
                else if( c == '"' )
                {
                    for( ++i; i < text.Length && text[i] != '"' && text[i] != '\n'; ++i )
                    {
                        if( text[i] == '\\' && i + 1 < text.Length ) s[i++] = '_';
                        s[i] = '_';
                    }
                    ++i;
                }
                else ++i;
            }
            return s.ToString();
        }

        private static int EndOf( string text, int at, char open, char close, int depth )
        {
            for( ; at < text.Length; ++at )
            {
                if( text[at] == open ) ++depth;
                else if( text[at] == close && --depth == 0 ) return at;
            }
            return text.Length;
        }

        /// <summary>Finds the increment part of each for loop. UCC emits it after the loop body.</summary>
        private static List<(int From, int To, int BodyEnd)> StepsIn( string text, int from, int to )
        {
            var steps = new List<(int, int, int)>();
            foreach( Match m in Regex.Matches( text.Substring( from, to - from ), @"\bfor\s*\(", RegexOptions.IgnoreCase ) )
            {
                int open = from + m.Index + m.Length - 1, close = EndOf( text, open, '(', ')', 0 ), depth = 0;
                var semicolons = new List<int>();
                for( int i = open + 1; i < close; ++i )
                {
                    if( text[i] == '(' ) ++depth;
                    else if( text[i] == ')' ) --depth;
                    else if( text[i] == ';' && depth == 0 ) semicolons.Add( i );
                }
                if( semicolons.Count != 2 ) continue;
                int body = close + 1;
                while( body < text.Length && char.IsWhiteSpace( text[body] ) ) ++body;
                int end = body < text.Length && text[body] == '{' ? EndOf( text, body, '{', '}', 0 ) : text.IndexOf( ';', Math.Min( body, text.Length ) );
                steps.Add( (semicolons[1] + 1, close, end < 0 ? text.Length : end) );
            }
            return steps;
        }

        /// <summary>Searches the source for decompiled code. Ignores whitespace, case, string contents and brackets because the bytecode does not preserve those.</summary>
        private static string PatternOf( string code )
        {
            var parts = new List<string>();
            foreach( Match m in Regex.Matches( code, @"[A-Za-z_][A-Za-z_0-9]*|\d+(?:\.\d+)?|'[^']*'|""[^""]*""|\S" ) )
            {
                string s = m.Value;
                if( s[0] == CodeWriter.Open || s[0] == CodeWriter.Close ) continue;
                if( s[0] == '\'' && s.Length > 1 ) parts.Add( @"'(?:[\w.]*\.)?" + Regex.Escape( s.Trim( '\'' ).Split( '.' ).Last() ) + "'" );
                else if( s[0] == '"' ) parts.Add( "\"[^\"]*\"" );
                else if( char.IsLetter( s[0] ) || s[0] == '_' ) parts.Add( @"\b" + s + @"\b" );
                else parts.Add( Regex.Escape( s ) );
            }
            return string.Join( @"[\s()]*", parts );
        }

        private static bool FindLine( string text, CompiledCode code, Hit hit, out int line, out List<int> others )
        {
            line = 0;
            others = new List<int>();
            string clean = Clean( text );
            int from = code.TextPos;
            if( from < 0 || from >= clean.Length ) return false;
            int to = EndOf( clean, from, '{', '}', 1 );
            var steps = StepsIn( clean, from, to );
            int LineAt( int pos ) { int n = 1; for( int i = 0; i < pos; ++i ) if( text[i] == '\n' ) ++n; return n; }

            List<int> LinesOf( string pattern )
            {
                var places = new List<(double Order, int Pos)>();
                foreach( Match m in Regex.Matches( clean.Substring( from, to - from ), pattern, RegexOptions.IgnoreCase ) )
                {
                    int pos = from + m.Index, before = pos - 1;
                    while( before >= from && char.IsWhiteSpace( clean[before] ) ) --before;
                    // B in A.B.C is not a match for a standalone B
                    if( before >= from && clean[before] == '.' ) continue;
                    double order = pos;
                    foreach( var step in steps ) if( step.From <= pos && pos < step.To ) order = step.BodyEnd - 0.5;
                    places.Add( (order, pos) );
                }
                return places.OrderBy( p => p.Order ).ThenBy( p => p.Pos ).Select( p => LineAt( p.Pos ) ).ToList();
            }

            const string Dot = @"\s*(?:\[[^\]]*\])?\s*\.";
            var lines = LinesOf( PatternOf( hit.Key ) + (hit.Kind == "none" ? Dot : "") );
            int nth = hit.Nth, count = hit.Count;
            if( lines.Count != count && hit.OtherKey != null )
            {
                var more = LinesOf( PatternOf( hit.OtherKey ) + (hit.OtherHasDot ? Dot : "") );
                if( more.Count == hit.OtherCount ) { lines = more; nth = hit.OtherNth; count = more.Count; }
            }
            if( lines.Count == 0 ) { line = LineAt( from ); return true; }
            line = lines[Math.Min( nth, lines.Count - 1 )];
            int picked = line;
            if( lines.Count != count ) others = lines.Where( l => l != picked ).Distinct().ToList();
            return true;
        }
    }
}
