using System;
using System.Collections.Generic;
using System.Linq;
using NetCheck;
using UELib;
using UELib.Core;

namespace UEExplorer
{
    /// <summary>
    /// Runs the network checker (the NetCheck folder) on the classes of a package.
    /// </summary>
    internal sealed class NetworkCheck : IDisposable
    {
        private readonly UnrealPackage _Package;
        // By name, and by package.name because two packages can have the same class
        private readonly Dictionary<string, UClass> _Classes = new( StringComparer.OrdinalIgnoreCase );
        private readonly Dictionary<UClass, ScriptClass?> _Read = new();
        // The packages that still have to be looked through when a class isn't found
        private readonly Queue<UnrealPackage> _Packages = new();
        private readonly HashSet<string> _SeenPackages = new( StringComparer.OrdinalIgnoreCase );
        private readonly List<UnrealPackage> _OpenedPackages = new();

        public NetworkCheck( UnrealPackage package )
        {
            _Package = package;
            _Packages.Enqueue( package );
            _SeenPackages.Add( package.PackageName );
        }

        /// <summary>The classes whose code couldn't be read.</summary>
        public List<string> Skipped { get; } = new();

        /// <summary>The packages with classes that these ones use, but that weren't found.</summary>
        public SortedSet<string> Missing { get; } = new( StringComparer.OrdinalIgnoreCase );

        public int Count { get; private set; }

        private Action<string>? _Progress;

        public List<Finding> Run( IReadOnlyList<UClass> classes, Action<string> progress )
        {
            _Progress = progress;
            AddNextPackage();
            var scripts = new List<ScriptClass>();
            for( int i = 0; i < classes.Count; ++i )
            {
                if( i % 10 == 0 )
                {
                    progress( $"Checking the networking, class {i + 1} of {classes.Count}" );
                }

                if( Read( classes[i] ) is { } script )
                {
                    scripts.Add( script );
                }
            }

            Count = scripts.Count;
            progress( "Checking the networking, looking for problems" );
            return new NetChecker( Find ).Check( scripts, new HashSet<ScriptClass>( scripts ) );
        }

        private ScriptClass? Find( string? package, string name )
        {
            string key = package == null ? name : $"{package}.{name}";
            UClass? uClass;
            while( !_Classes.TryGetValue( key, out uClass ) && _Packages.Count > 0 )
            {
                AddNextPackage();
            }

            return uClass != null || _Classes.TryGetValue( name, out uClass ) ? Read( uClass ) : null;
        }

        private void AddNextPackage()
        {
            foreach( var uClass in _Packages.Dequeue().Objects.OfType<UClass>().ToList() )
            {
                if( uClass.ExportTable == null )
                {
                    var other = _Package.ImportLinker?.FindObject( uClass )?.Package;
                    if( other == null && uClass.Outer is { } outer && _Package.ImportLinker?.MissingPackages.Contains( outer.Name ) != false )
                    {
                        Missing.Add( outer.Name );
                    }

                    if( other != null && _SeenPackages.Add( other.PackageName ) )
                    {
                        if( Open( other.FullPackageName ) is { } opened )
                        {
                            _Packages.Enqueue( opened );
                        }
                        else
                        {
                            Missing.Add( other.PackageName );
                        }
                    }
                }
                else if( uClass.Name != "None" )
                {
                    _Classes[$"{uClass.Package.PackageName}.{uClass.Name}"] = uClass;
                    if( !_Classes.ContainsKey( uClass.Name ) )
                    {
                        _Classes.Add( uClass.Name, uClass );
                    }
                }
            }
        }

        // The import linker has it already, but it closes the file and then there's no code to read.
        private UnrealPackage? Open( string path )
        {
            _Progress?.Invoke( $"Checking the networking, opening {System.IO.Path.GetFileName( path )}" );
            bool suppressSignature = UnrealConfig.SuppressSignature;
            try
            {
                // Killing Floor and Red Orchestra packages have another signature.
                UnrealConfig.SuppressSignature = true;
                var package = UnrealLoader.LoadPackage( path );
                _OpenedPackages.Add( package );
                package.NTLPackage = _Package.NTLPackage;
                package.ImportLinker = _Package.ImportLinker;
                package.InitializePackage();
                return package;
            }
            catch( Exception exception )
            {
                Console.WriteLine( "Couldn't open " + path + "\r\n" + exception );
                return null;
            }
            finally
            {
                UnrealConfig.SuppressSignature = suppressSignature;
            }
        }

        public void Dispose()
        {
            foreach( var package in _OpenedPackages )
            {
                // Disposing it would take the linker of our package down with it.
                package.ImportLinker?.Forget( package );
                package.ImportLinker = null;
                package.Dispose();
            }
        }

        private ScriptClass? Read( UClass uClass )
        {
            if( _Read.TryGetValue( uClass, out var script ) )
            {
                return script;
            }

            try
            {
                // The same text that the editor shows, or the lines won't match.
                string text = uClass.GetDisplayText( out _ ).Trim( '\r', '\n' );
                script = new ScriptClass( text, uClass.Name, uClass.Package.PackageName );
                // class Pawn extends Pawn, the text doesn't say that the other one is from Engine
                if( uClass.Super is { } parent )
                {
                    script.ParentPackage = (parent.ExportTable == null ? parent.Outer?.Name : parent.Package.PackageName)?.ToLowerInvariant();
                }
            }
            catch( Exception exception )
            {
                Console.WriteLine( "Couldn't check " + uClass.Name + "\r\n" + exception );
                Skipped.Add( uClass.Name );
            }

            _Read.Add( uClass, script );
            return script;
        }
    }
}
