using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using com.espertech.esper.compat;
using com.espertech.esper.compat.function;

using Microsoft.CodeAnalysis;

#if NETCOREAPP3_0_OR_GREATER
#endif

namespace com.espertech.esper.common.client.artifact
{
    public abstract class BaseArtifactRepository : IArtifactRepository
    {
        /// <summary>
        /// Dictionary that maps ids to artifacts.
        /// </summary>
        private readonly IDictionary<string, ArtifactEntry> _idToArtifact;

        /// <summary>
        /// Compile artifacts deployed into this repository.  They are held so that, while deployed, they stay
        /// available to the repository that registered them (for example as metadata references for later
        /// compiles against the runtime path), even after the caller has released the EPCompiled.
        /// </summary>
        private readonly IList<ICompileArtifact> _deployedSources;

        /// <summary>
        /// When true, registered artifacts are held weakly until their assembly is materialized.
        /// </summary>
        private readonly bool _holdRegisteredWeakly;

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="holdRegisteredWeakly">
        /// true to hold registered (compile) artifacts weakly, so that they are released together with the
        /// EPCompiled (or deployment) that owns them; false to hold them for the lifetime of the repository
        /// </param>
        protected BaseArtifactRepository(bool holdRegisteredWeakly = false)
        {
            _idToArtifact = new Dictionary<string, ArtifactEntry>();
            _deployedSources = new List<ICompileArtifact>();
            _holdRegisteredWeakly = holdRegisteredWeakly;
        }

        /// <summary>
        /// Returns an enumerable of all artifacts
        /// </summary>
        public IEnumerable<IArtifact> Artifacts {
            get {
                lock (_idToArtifact) {
                    return LiveArtifacts().ToList();
                }
            }
        }

        public IEnumerable<ICompileArtifact> CompileArtifacts => Artifacts.OfType<ICompileArtifact>();

        public IEnumerable<IRuntimeArtifact> RuntimeArtifacts => Artifacts.OfType<IRuntimeArtifact>();

        /// <summary>
        /// Performs cleanup on the repository.
        /// </summary>
        public virtual void Dispose()
        {
            lock (_idToArtifact) {
                _idToArtifact.Clear();
                _deployedSources.Clear();
            }
        }

        protected abstract Supplier<Assembly> MaterializeAssemblySupplier(byte[] image);


        /// <summary>
        /// Registers an image with the repository and returns a unique id for that artifact.
        /// </summary>
        /// <returns></returns>
        public ICompileArtifact Register(EPCompilationUnit compilationUnit)
        {
            var image = compilationUnit.Image;
            var id = compilationUnit.Name;
            var metadataReference = MetadataReference.CreateFromImage(image);
            var materializer = MaterializeAssemblySupplier(image);
            var artifact = new DefaultArtifact(id) {
                Image = image,
                MetadataReference = metadataReference,
                TypeNames = compilationUnit.TypeNames
            };

            var entry = new ArtifactEntry(artifact, _holdRegisteredWeakly);
            artifact.AssemblySupplier = () => {
                var assembly = materializer.Invoke();
                entry.Pin(artifact);
                return assembly;
            };

            lock (_idToArtifact) {
                if (_holdRegisteredWeakly) {
                    PruneCollected();
                }

                _idToArtifact[id] = entry;
            }

            return artifact;
        }

        /// <summary>
        /// Resolves an artifact from the repository.
        /// </summary>
        /// <param name="artifactId"></param>
        /// <returns></returns>
        public IRuntimeArtifact Resolve(string artifactId)
        {
            lock (_idToArtifact) {
                _idToArtifact.TryGetValue(artifactId, out var entry);
                var artifact = entry?.Target;
                if (artifact is IRuntimeArtifact runtimeArtifact) {
                    return runtimeArtifact;
                }
                else if (artifact is ICompileArtifact compileArtifact) {
                    throw new NotSupportedException();
                }

                return null;
            }
        }

        /// <summary>
        /// Returns an enumeration of all metadata references.
        /// </summary>
        public IEnumerable<MetadataReference> AllMetadataReferences {
            get {
                lock (_idToArtifact) {
                    return LiveArtifacts().OfType<ICompileArtifact>().Select(_ => _.MetadataReference).ToList();
                }
            }
        }

        /// <summary>
        /// Takes an artifact that existed in one repository and deploys it in
        /// another.  Deployment materializes the assembly.
        /// </summary>
        /// <param name="source"></param>
        /// <returns></returns>
        public ICompileArtifact Deploy(ICompileArtifact source)
        {
            // the artifact id, it does not change
            var artifactId = source.Id;
            // the source artifact image
            var artifactImage = source.Image;
            // materializer; when the source assembly is already loaded (for example a json class that was needed
            // at compile time) it is shared, since a second copy would define distinct types with the same names
            var materializer = source is IRuntimeArtifact { HasMaterializedAssembly: true } runtimeSource
                ? () => runtimeSource.Assembly
                : MaterializeAssemblySupplier(artifactImage);
            // create the runtime artifact
            var target = new DefaultArtifact(artifactId) {
                Image = artifactImage,
                // no metadata references for runtime artifacts
                MetadataReference = null,
                AssemblySupplier = materializer,
                TypeNames = source.TypeNames
            };

            // register with this repository
            lock (_idToArtifact) {
                _idToArtifact[artifactId] = new ArtifactEntry(target, false);
                _deployedSources.Add(source);
            }

            return target;
        }

        /// <summary>
        /// Creates a classLoader.
        /// </summary>
        /// <value></value>
        public virtual TypeResolver TypeResolver => null;

        /// <summary>
        /// Returns the artifacts that are still reachable.  Call while holding the lock.
        /// </summary>
        private IEnumerable<IArtifact> LiveArtifacts()
        {
            return _idToArtifact.Values
                .Select(_ => _.Target)
                .Where(_ => _ != null);
        }

        /// <summary>
        /// Removes the entries of artifacts that have been collected.  Call while holding the lock.
        /// </summary>
        private void PruneCollected()
        {
            var collected = _idToArtifact
                .Where(_ => _.Value.Target == null)
                .Select(_ => _.Key)
                .ToList();
            foreach (var id in collected) {
                _idToArtifact.Remove(id);
            }
        }

        /// <summary>
        /// Holds an artifact either strongly or weakly.  A weakly held artifact is pinned (held strongly) once its
        /// assembly is materialized: the assembly is then held by the load context anyway, and later lookups by
        /// name (type resolution, assembly resolution) must still find it.
        /// </summary>
        private class ArtifactEntry
        {
            private volatile IArtifact _strong;
            private readonly System.WeakReference<IArtifact> _weak;

            public ArtifactEntry(
                IArtifact artifact,
                bool weak)
            {
                if (weak) {
                    _weak = new System.WeakReference<IArtifact>(artifact);
                }
                else {
                    _strong = artifact;
                }
            }

            public IArtifact Target {
                get {
                    var strong = _strong;
                    if (strong != null) {
                        return strong;
                    }

                    return _weak.TryGetTarget(out var artifact) ? artifact : null;
                }
            }

            public void Pin(IArtifact artifact)
            {
                _strong = artifact;
            }
        }
    }
}
