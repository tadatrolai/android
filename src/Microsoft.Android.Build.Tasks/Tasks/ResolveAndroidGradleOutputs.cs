using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Java.Interop.Tools.Maven.Models;
using Microsoft.Android.Build.Tasks;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Xamarin.Android.Tasks;
using Properties = Xamarin.Android.Tasks.Properties;

namespace Microsoft.Android.Tasks;

/// <summary>
/// Reads %(OutputPath)net-android-gradle.results.json for each AndroidGradleProject and
/// returns the recorded outputs. Validate-only builds delete invalid results outside design-time
/// builds, so the next build runs Gradle again.
/// </summary>
[MSBuildMultiThreadableTask]
public class ResolveAndroidGradleOutputs : MultithreadedAndroidTask
{
	public const string ResultsFileName = "net-android-gradle.results.json";
	public const string DependenciesFileName = "net-android-gradle.dependencies.json";
	const int SchemaVersion = 1;

	public override string TaskPrefix => "RAGO";

	public ITaskItem []? Projects { get; set; }

	public bool ValidateOnly { get; set; }
	public bool RequireValidResults { get; set; }
	public bool DesignTimeBuild { get; set; }
	public ITaskItem []? ExistingAndroidLibraries { get; set; }
	public ITaskItem []? ProjectReferenceLibraries { get; set; }
	public ITaskItem []? ProjectReferences { get; set; }
	public ITaskItem []? References { get; set; }
	public ITaskItem []? PackageReferences { get; set; }
	public string? ProjectAssetsFile { get; set; }
	public string? TargetFramework { get; set; }
	public string? RuntimeIdentifier { get; set; }
	public string? ReferenceCacheFile { get; set; }
	public string? ReferenceOutputDirectory { get; set; }
	public bool ReadReferenceCache { get; set; }

	[Output]
	public ITaskItem []? AndroidLibraries { get; set; }

	[Output]
	public ITaskItem []? ReplacedAndroidLibraries { get; set; }

	[Output]
	public ITaskItem []? AppOutputs { get; set; }

	[Output]
	public ITaskItem []? ReferenceOutputs { get; set; }

	public override bool RunTask ()
	{
		ReferenceOutputs = null;
		if (ReadReferenceCache) {
			return ReadReferenceOutputs ();
		}
		var libraries = new List<ITaskItem> ();
		var apps = new List<ITaskItem> ();
		var dependencies = new Dictionary<string, DependencyOutput> (StringComparer.Ordinal);
		var referenceOutputs = new Dictionary<string, ReferenceOutput> (StringComparer.Ordinal);
		foreach (var project in Projects ?? []) {
			string results = TaskEnvironment.GetAbsolutePath (Path.Combine (project.GetMetadata ("OutputPath"), ResultsFileName));
			if (!File.Exists (results)) {
				if (RequireValidResults && !DesignTimeBuild) {
					Log.LogCodedError ("XAGRDL1002", Properties.Resources.XAGRDL1002, results);
				}
				continue;
			}
			var outputs = Read (results, TaskEnvironment);
			if (outputs is null) {
				if (RequireValidResults && !DesignTimeBuild) {
					Log.LogCodedError ("XAGRDL1002", Properties.Resources.XAGRDL1002, results);
					continue;
				}
				Log.LogDebugMessage ("Ignoring invalid or stale Gradle results '{0}'.", results);
				if (ValidateOnly && !DesignTimeBuild) {
					File.Delete (results);
				}
				continue;
			}
			if (IsTrue (project, "_AndroidGradleResolveDependencies")) {
				string manifest = TaskEnvironment.GetAbsolutePath (Path.Combine (project.GetMetadata ("OutputPath"), DependenciesFileName));
				if (ReadDependencies (manifest) is { } resolved) {
					if (!ValidateOnly) {
						foreach (var dependency in resolved) {
							AddDependency (dependency);
						}
					}
				} else if (RequireValidResults && !DesignTimeBuild) {
					Log.LogCodedError ("XAGRDL1002", Properties.Resources.XAGRDL1002, manifest);
				} else if (ValidateOnly && !DesignTimeBuild) {
					Log.LogDebugMessage ("Ignoring invalid or stale Gradle dependency results '{0}'.", manifest);
					File.Delete (manifest);
				} else if (!DesignTimeBuild) {
					Log.LogCodedError ("XAGRDL1002", Properties.Resources.XAGRDL1002, manifest);
				}
			}
			if (ValidateOnly) {
				continue;
			}
			foreach (var (path, kind) in outputs) {
				var item = new TaskItem (path);
				if (kind == "apk") {
					apps.Add (item);
				} else if (string.Equals (project.GetMetadata ("CreateAndroidLibrary"), "true", StringComparison.OrdinalIgnoreCase)) {
					item.SetMetadata ("Bind", project.GetMetadata ("Bind"));
					item.SetMetadata ("Pack", project.GetMetadata ("Pack"));
					item.SetMetadata ("Visible", project.GetMetadata ("Visible"));
					libraries.Add (item);
				}
			}
		}
		var upstreamBindings = new Dictionary<string, UpstreamBinding> (StringComparer.Ordinal);
		foreach (var item in ProjectReferenceLibraries ?? []) {
			if (!Artifact.TryParse (item.GetMetadata ("_AndroidGradleDependencyArtifact"), allowClassifier: true, out var artifact)) {
				continue;
			}
			string sourceProject = item.GetMetadata ("MSBuildSourceProjectFile");
			AddDependency (new (item.ItemSpec, artifact, Bind: false, Reference: true,
				SourceProjectFile: sourceProject.Length != 0 ? CanonicalPath (sourceProject) : ""));
			if (item.GetMetadata ("_AndroidGradleUpstreamBindingVersion") is { Length: > 0 } version) {
				string identity = GetArtifactIdentity (artifact);
				var binding = new Artifact (artifact.GroupId, artifact.Id, version);
				// Every upstream binding must support the selected binary, not just the newest binding.
				if (!upstreamBindings.TryGetValue (identity, out var previous) || CompareVersions (binding, previous.Artifact) < 0) {
					string project = item.GetMetadata ("MSBuildSourceProjectFile");
					string name = project.Length != 0 ? project : item.ItemSpec;
					upstreamBindings [identity] = new (binding, name);
				}
			}
		}
		var replaced = new List<ITaskItem> ();
		if (dependencies.Count != 0) {
			ResolveDependencies (dependencies.Values, upstreamBindings, referenceOutputs, libraries, replaced);
		}
		AndroidLibraries = libraries.ToArray ();
		ReplacedAndroidLibraries = replaced.ToArray ();
		AppOutputs = apps.ToArray ();
		if (!ValidateOnly && !DesignTimeBuild && !Log.HasLoggedErrors && ReferenceCacheFile is { Length: > 0 } cacheFile) {
			WriteReferenceOutputs (cacheFile, referenceOutputs.Values);
		}
		return !Log.HasLoggedErrors;

		void AddDependency (DependencyOutput dependency)
		{
			string identity = GetArtifactIdentity (dependency.Artifact);
			var candidate = new DependencyCandidate (CanonicalPath (dependency.Path), dependency.Artifact,
				dependency.Reference, dependency.SourceProjectFile);
			if (dependencies.TryGetValue (identity, out var previous)) {
				int order = CompareVersions (dependency.Artifact, previous.Artifact);
				var selected = order > 0 || (order == 0 && (dependency.Reference != previous.Reference
					? dependency.Reference : StringComparer.Ordinal.Compare (dependency.Path, previous.Path) < 0))
					? dependency : previous;
				dependencies [identity] = selected with {
					Bind = dependency.Bind || previous.Bind,
					Candidates = previous.Candidates.Append (candidate).Distinct ().ToArray (),
				};
			} else {
				dependencies.Add (identity, dependency with { Candidates = [candidate] });
			}
		}
	}

	void ResolveDependencies (IEnumerable<DependencyOutput> dependencies, Dictionary<string, UpstreamBinding> upstreamBindings,
			Dictionary<string, ReferenceOutput> referenceOutputs, List<ITaskItem> libraries, List<ITaskItem> replaced)
	{
		var providers = GetExistingArtifacts ();
		var pathComparer = OperatingSystem.IsWindows () ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
		var paths = new Dictionary<string, ITaskItem> (pathComparer);
		foreach (var item in (ExistingAndroidLibraries ?? []).Concat (libraries)) {
			paths.TryAdd (CanonicalPath (item.ItemSpec), item);
		}
		var replacements = new Dictionary<ITaskItem, ITaskItem> ();
		var resolved = new List<ResolvedDependency> ();
		foreach (var dependency in dependencies) {
			string identity = GetArtifactIdentity (dependency.Artifact);
			providers.TryGetValue (identity, out var provider);
			if (SelectCandidate (dependency, provider, pathComparer) is not { } candidate) {
				continue;
			}
			var artifact = candidate.Artifact;
			string path = CanonicalPath (candidate.Path);
			bool bind = dependency.Bind;
			ITaskItem? existing = null;
			if (provider?.Library is not null) {
				if (CompareVersions (artifact, provider.Artifact) > 0) {
					Log.LogCodedError ("XAGRDL1003", Properties.Resources.XAGRDL1003, identity, artifact.Version, provider.Artifact.Version, provider.Name);
					continue;
				}
				existing = provider.Library;
				artifact = provider.Artifact;
			}
			if (existing is null) {
				paths.TryGetValue (path, out existing);
			}
			string upstreamVersion = "";
			string bindingName = "";
			if (upstreamBindings.TryGetValue (identity, out var upstream)) {
				upstreamVersion = upstream.Artifact.Version;
				bindingName = upstream.Name;
				if (CompareVersions (artifact, upstream.Artifact) > 0) {
					Log.LogCodedError ("XAGRDL1003", Properties.Resources.XAGRDL1003, identity, artifact.Version, upstreamVersion, upstream.Name);
					continue;
				}
				if (bind) {
					Log.LogCodedWarning ("XAGRDL1004", Properties.Resources.XAGRDL1004, artifact.VersionedArtifactString, upstream.Name, upstreamVersion);
					bind = false;
				}
			}
			if (provider is not null) {
				Artifact? binding = provider.ExternalBindingArtifact ?? provider.LocalBindingArtifact;
				if (binding is { } providerBinding) {
					string providerBindingName = provider.ExternalBindingArtifact is not null
						? provider.ExternalBindingName : provider.LocalBindingName;
					var checkedArtifact = provider.Library is null && provider.PackagedArtifact is { } packagedArtifact
						? packagedArtifact : artifact;
					if (CompareVersions (checkedArtifact, providerBinding) > 0) {
						Log.LogCodedError ("XAGRDL1003", Properties.Resources.XAGRDL1003, identity, checkedArtifact.Version, providerBinding.Version, providerBindingName);
						continue;
					}
					if (bind) {
						Log.LogCodedWarning ("XAGRDL1004", Properties.Resources.XAGRDL1004, dependency.Artifact.VersionedArtifactString, providerBindingName, providerBinding.Version);
					}
					bind = false;
					if (provider.ExternalBindingArtifact is { } externalBinding) {
						if (upstreamVersion.Length == 0 ||
								CompareVersions (new Artifact (artifact.GroupId, artifact.Id, upstreamVersion), externalBinding) > 0) {
							upstreamVersion = externalBinding.Version;
							bindingName = provider.ExternalBindingName;
						}
					} else if (provider.LocalBindingArtifact is { } localBinding &&
							(existing is null || !IsTrue (existing, "Bind")) &&
							(upstreamVersion.Length == 0 ||
								CompareVersions (new Artifact (artifact.GroupId, artifact.Id, upstreamVersion), localBinding) > 0)) {
						upstreamVersion = localBinding.Version;
						bindingName = provider.LocalBindingName;
					}
				}
				if (provider.HasPackagedPayload && provider.Library is null) {
					continue;
				}
			}
			if (existing is not null) {
				if (existing.GetMetadata ("NuGetPackageId").Length != 0) {
					continue;
				}
				if (!replacements.TryGetValue (existing, out var replacement)) {
					replacement = new TaskItem (existing);
					replacements.Add (existing, replacement);
					if (!libraries.Remove (existing)) {
						replaced.Add (existing);
					}
					libraries.Add (replacement);
				}
				replacement.SetMetadata ("_AndroidGradleDependency", "Existing");
				AddMetadataValue (replacement, "_AndroidGradleDependencyArtifacts", replacement.GetMetadata ("_AndroidGradleDependencyArtifact"));
				AddMetadataValue (replacement, "_AndroidGradleDependencyArtifacts", artifact.VersionedArtifactString);
				replacement.SetMetadata ("_AndroidGradleDependencyArtifact", artifact.VersionedArtifactString);
				replacement.SetMetadata ("_AndroidGradleUpstreamBindingVersion", upstreamVersion);
				bool localBinding = bind || (upstreamVersion.Length == 0 && IsTrue (existing, "Bind"));
				resolved.Add (new (replacement, identity, artifact, upstreamVersion, localBinding, bindingName));
				continue;
			}
			var item = new TaskItem (path);
			item.SetMetadata ("Pack", "false");
			item.SetMetadata ("JavaArtifact", artifact.VersionedArtifactString);
			item.SetMetadata ("JavaVersion", artifact.Version);
			if (artifact.Classifier is string classifier) {
				item.SetMetadata ("JavaClassifier", classifier);
			}
			item.SetMetadata ("VerifyDependencies", "false");
			item.SetMetadata ("_AndroidGradleDependency", candidate.IsProjectReference ? "ProjectReference" : "true");
			item.SetMetadata ("_AndroidGradleDependencyArtifact", artifact.VersionedArtifactString);
			item.SetMetadata ("_AndroidGradleDependencyArtifacts", artifact.VersionedArtifactString);
			item.SetMetadata ("_AndroidGradleUpstreamBindingVersion", upstreamVersion);
			paths.Add (path, item);
			libraries.Add (item);
			resolved.Add (new (item, identity, artifact, upstreamVersion, bind, bindingName));
		}

		foreach (var group in resolved.GroupBy (r => CanonicalPath (r.Library.ItemSpec), pathComparer)) {
			var dependenciesForPath = group.ToArray ();
			var localBindings = dependenciesForPath.Where (r => r.LocalBinding).ToArray ();
			var externalBindings = dependenciesForPath.Where (r => r.UpstreamBindingVersion.Length != 0).ToArray ();
			bool bind = localBindings.Length != 0 && externalBindings.Length == 0;
			string path = group.Key;
			var library = libraries.FirstOrDefault (l => pathComparer.Equals (CanonicalPath (l.ItemSpec), path))
				?? dependenciesForPath [0].Library;
			library.SetMetadata ("Bind", bind ? "true" : "false");
			string upstreamVersion = GetMinimumVersion (externalBindings.Select (r => r.UpstreamBindingVersion), dependenciesForPath [0].Artifact);
			library.SetMetadata ("_AndroidGradleUpstreamBindingVersion", upstreamVersion);

			if (localBindings.Length != 0 && externalBindings.Length != 0) {
				Log.LogCodedError ("XAGRDL1005", Properties.Resources.XAGRDL1005,
					library.ItemSpec,
					string.Join (", ", localBindings.Select (r => GetArtifactIdentity (r.Artifact)).Distinct ()),
					string.Join (", ", externalBindings.Select (r => r.BindingName).Where (n => n.Length != 0).Distinct ()));
			}

			foreach (var resolvedDependency in dependenciesForPath) {
				string bindingVersion = bind ? resolvedDependency.Artifact.Version : resolvedDependency.UpstreamBindingVersion;
				AddReferenceOutput (library, resolvedDependency.Identity, resolvedDependency.Artifact, bindingVersion, referenceOutputs);
			}
		}
	}

	DependencyCandidate? SelectCandidate (DependencyOutput dependency, ExistingArtifact? provider, StringComparer pathComparer)
	{
		string selectedPath = CanonicalPath (dependency.Path);
		var selected = dependency.Candidates.FirstOrDefault (c =>
			pathComparer.Equals (c.Path, selectedPath) &&
			c.IsProjectReference == dependency.Reference &&
			CompareVersions (c.Artifact, dependency.Artifact) == 0);
		if (selected is null) {
			return null;
		}
		if (provider is not { ProjectReferenceOnly: true } || provider.ProjectReferenceOwners.Length == 0) {
			return selected;
		}
		bool hasOwnedReferencePayload = dependency.Candidates.Any (c =>
			c.IsProjectReference && provider.ProjectReferenceOwners.Contains (c.SourceProjectFile, pathComparer));
		if (!selected.IsProjectReference) {
			return hasOwnedReferencePayload || provider.Library is not null ? selected : null;
		}
		if (provider.ProjectReferenceOwners.Contains (selected.SourceProjectFile, pathComparer)) {
			return selected;
		}

		var candidates = dependency.Candidates.Where (c => CompareVersions (c.Artifact, selected.Artifact) == 0).ToArray ();
		var eligibleReference = candidates
			.Where (c => c.IsProjectReference && provider.ProjectReferenceOwners.Contains (c.SourceProjectFile, pathComparer))
			.OrderBy (c => c.Path, pathComparer)
			.FirstOrDefault ();
		if (eligibleReference is not null) {
			return eligibleReference;
		}
		var localPayload = candidates.Where (c => !c.IsProjectReference).OrderBy (c => c.Path, pathComparer).FirstOrDefault ();
		if (localPayload is not null && hasOwnedReferencePayload) {
			return localPayload;
		}
		return provider.Library is null ? null : selected;
	}

	string GetMinimumVersion (IEnumerable<string> versions, Artifact artifact)
	{
		string minimum = "";
		foreach (string version in versions) {
			if (minimum.Length == 0 || CompareVersions (new Artifact (artifact.GroupId, artifact.Id, version),
					new Artifact (artifact.GroupId, artifact.Id, minimum)) < 0) {
				minimum = version;
			}
		}
		return minimum;
	}

	void AddReferenceOutput (ITaskItem library, string identity, Artifact artifact, string bindingVersion,
			Dictionary<string, ReferenceOutput> referenceOutputs)
	{
		if (!string.Equals (library.GetMetadata ("Pack"), "false", StringComparison.OrdinalIgnoreCase)) {
			return;
		}
		string copiedPath = "";
		if (Path.GetExtension (library.ItemSpec).Equals (".aar", StringComparison.OrdinalIgnoreCase) &&
				!string.IsNullOrWhiteSpace (ReferenceOutputDirectory)) {
			copiedPath = CanonicalPath (Path.Combine (ReferenceOutputDirectory, Path.GetFileName (library.ItemSpec)));
		}
		referenceOutputs [identity] = new (CanonicalPath (library.ItemSpec), artifact.VersionedArtifactString, bindingVersion, copiedPath);
	}

	Dictionary<string, ExistingArtifact> GetExistingArtifacts ()
	{
		var existing = new Dictionary<string, ExistingArtifact> (StringComparer.Ordinal);
		foreach (var item in ExistingAndroidLibraries ?? []) {
			bool packagePayload = item.GetMetadata ("NuGetPackageId").Length != 0;
			Add (item, item, IsTrue (item, "Bind"), packagePayload, projectReference: false, packagePayload);
		}
		foreach (var item in ProjectReferences ?? []) {
			Add (item, null, localBinding: false, externalBinding: true, projectReference: true, packagePayload: false);
		}
		foreach (var item in References ?? []) {
			Add (item, null, localBinding: false, externalBinding: true, projectReference: false, packagePayload: false);
		}
		foreach (var item in PackageReferences ?? []) {
			Add (item, null, localBinding: false, externalBinding: true, projectReference: false, packagePayload: true);
		}
		if (ProjectAssetsFile is { Length: > 0 } assetsFile && TargetFramework is { Length: > 0 } framework) {
			string assets = TaskEnvironment.GetAbsolutePath (assetsFile);
			if (File.Exists (assets) && NuGetPackageVersionFinder.Create (assets, Log, TaskEnvironment, framework, RuntimeIdentifier) is { } finder) {
				foreach (var (name, version) in finder.TargetPackages) {
					if ((PackageReferences ?? []).Any (p => string.Equals (p.ItemSpec, name, StringComparison.OrdinalIgnoreCase) && p.GetMetadata ("JavaArtifact").Length != 0)) {
						continue;
					}
					foreach (var artifact in finder.GetArtifactsInNugetPackage (name, version, Log)) {
						Register (new (artifact, name, null, null, "", artifact, name, [], false, true, artifact));
					}
				}
			}
		}
		return existing;

		void Add (ITaskItem item, ITaskItem? library, bool localBinding, bool externalBinding, bool projectReference, bool packagePayload)
		{
			foreach (var artifact in GetArtifacts (item)) {
				Register (new (artifact, item.ItemSpec, library,
					localBinding ? artifact : null, localBinding ? item.ItemSpec : "",
					externalBinding ? artifact : null, externalBinding ? item.ItemSpec : "",
					projectReference ? [CanonicalPath (item.ItemSpec)] : [],
					projectReference, packagePayload, packagePayload ? artifact : null));
			}
		}

		void Register (ExistingArtifact candidate)
		{
			string identity = GetArtifactIdentity (candidate.Artifact);
			if (!existing.TryGetValue (identity, out var previous)) {
				existing.Add (identity, candidate);
				return;
			}
			bool candidateHasLibrary = candidate.Library is not null;
			bool previousHasLibrary = previous.Library is not null;
			var selected = previous;
			if (candidateHasLibrary && !previousHasLibrary) {
				selected = candidate;
			} else if (candidateHasLibrary && previousHasLibrary) {
				int comparison = CompareVersions (candidate.Artifact, previous.Artifact);
				if (comparison > 0 || (comparison == 0 &&
						(candidate.ExternalBindingArtifact is not null && previous.ExternalBindingArtifact is null ||
						 candidate.LocalBindingArtifact is not null && previous.LocalBindingArtifact is null))) {
					selected = candidate;
				}
			}
			SelectMinimum (previous.LocalBindingArtifact, previous.LocalBindingName,
				candidate.LocalBindingArtifact, candidate.LocalBindingName, out var localBinding, out string localBindingName);
			SelectMinimum (previous.ExternalBindingArtifact, previous.ExternalBindingName,
				candidate.ExternalBindingArtifact, candidate.ExternalBindingName, out var externalBinding, out string externalBindingName);
			SelectMinimum (previous.PackagedArtifact, previous.Name,
				candidate.PackagedArtifact, candidate.Name, out var packagedArtifact, out _);
			string [] projectReferenceOwners = previous.ProjectReferenceOwners.Concat (candidate.ProjectReferenceOwners)
				.Distinct (OperatingSystem.IsWindows () ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray ();
			existing [identity] = selected with {
				LocalBindingArtifact = localBinding,
				LocalBindingName = localBindingName,
				ExternalBindingArtifact = externalBinding,
				ExternalBindingName = externalBindingName,
				ProjectReferenceOwners = projectReferenceOwners,
				ProjectReferenceOnly = previous.ProjectReferenceOnly && candidate.ProjectReferenceOnly,
				HasPackagedPayload = previous.HasPackagedPayload || candidate.HasPackagedPayload,
				PackagedArtifact = packagedArtifact,
			};
		}

		static void SelectMinimum (Artifact? current, string currentName, Artifact? candidate, string candidateName,
				out Artifact? selected, out string selectedName)
		{
			selected = current;
			selectedName = currentName;
			if (candidate is { } candidateArtifact &&
					(current is not { } currentArtifact || CompareVersions (candidateArtifact, currentArtifact) < 0)) {
				selected = candidateArtifact;
				selectedName = candidateName;
			}
		}
	}

	internal static IEnumerable<Artifact> GetArtifacts (ITaskItem item)
	{
		foreach (string coordinate in item.GetJavaArtifactSpecs ()) {
			if (Artifact.TryParse (coordinate, allowClassifier: true, out var artifact)) {
				yield return artifact;
			}
		}
	}

	internal static string GetArtifactIdentity (Artifact artifact) => GetArtifactIdentity (artifact.ArtifactString, artifact.Classifier);
	internal static string GetArtifactIdentity (string module, string? classifier) => string.IsNullOrEmpty (classifier) ? module : $"{module}:{classifier}";
	internal static int CompareVersions (Artifact left, Artifact right) => MavenVersion.Parse (left.Version).CompareTo (MavenVersion.Parse (right.Version));
	static bool IsTrue (ITaskItem item, string metadata) => string.Equals (item.GetMetadata (metadata), "true", StringComparison.OrdinalIgnoreCase);
	static void AddMetadataValue (ITaskItem item, string metadata, string value)
	{
		if (value.Length == 0) {
			return;
		}
		string current = item.GetMetadata (metadata);
		if (current.Split (',', StringSplitOptions.RemoveEmptyEntries).Contains (value, StringComparer.Ordinal)) {
			return;
		}
		item.SetMetadata (metadata, current.Length == 0 ? value : $"{current},{value}");
	}
	string CanonicalPath (string path) => TaskEnvironment.GetAbsolutePath (path).GetCanonicalForm ().Value;

	record DependencyOutput (string Path, Artifact Artifact, bool Bind, bool Reference = false, string SourceProjectFile = "")
	{
		public DependencyCandidate [] Candidates { get; init; } = [];
	}
	record DependencyCandidate (string Path, Artifact Artifact, bool IsProjectReference, string SourceProjectFile);
	record ResolvedDependency (ITaskItem Library, string Identity, Artifact Artifact, string UpstreamBindingVersion,
		bool LocalBinding, string BindingName);
	record UpstreamBinding (Artifact Artifact, string Name);
	record ExistingArtifact (Artifact Artifact, string Name, ITaskItem? Library, Artifact? LocalBindingArtifact, string LocalBindingName,
		Artifact? ExternalBindingArtifact, string ExternalBindingName, string [] ProjectReferenceOwners, bool ProjectReferenceOnly,
		bool HasPackagedPayload, Artifact? PackagedArtifact);
	record ReferenceOutput (string Path, string Artifact, string BindingVersion, string? CopiedPath = null, bool IsAarCopyOnly = false);

	void WriteReferenceOutputs (string cacheFile, IEnumerable<ReferenceOutput> outputs)
	{
		var path = TaskEnvironment.GetAbsolutePath (cacheFile).GetCanonicalForm ();
		var array = outputs.ToArray ();
		var activeAarCopies = array.Select (o => o.CopiedPath)
			.OfType<string> ()
			.Where (p => p.Length > 0)
			.ToHashSet (OperatingSystem.IsWindows () ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
		// Old AAR copies can remain beside the target assembly after the selected version changes.
		var staleAarCopies = ReadPreviousAarCopies (path.Value)
			.Where (p => !activeAarCopies.Contains (p) && File.Exists (TaskEnvironment.GetAbsolutePath (p)))
			.Select (p => new ReferenceOutput (p, "", "", IsAarCopyOnly: true));
		array = array.Concat (staleAarCopies).Distinct ().ToArray ();
		Files.CopyIfStringChanged (JsonSerializer.Serialize (array), path);
		ReferenceOutputs = array.SelectMany (CreateReferenceItems).ToArray ();
	}

	IEnumerable<string> ReadPreviousAarCopies (string cacheFile)
	{
		string absoluteCacheFile = TaskEnvironment.GetAbsolutePath (cacheFile);
		if (!File.Exists (absoluteCacheFile)) {
			return [];
		}
		try {
			var outputs = JsonSerializer.Deserialize<ReferenceOutput []> (File.ReadAllBytes (absoluteCacheFile));
			if (outputs is null) {
				return [];
			}
			return outputs
				.SelectMany (o => {
					if (o is null) {
						return Enumerable.Empty<string> ();
					}
					if (o.IsAarCopyOnly) {
						return new [] { o.Path };
					}
					return o.CopiedPath is { Length: > 0 } copiedPath ? new [] { copiedPath } : Enumerable.Empty<string> ();
				})
				.Where (p => Path.IsPathFullyQualified (p) && Path.GetExtension (p).Equals (".aar", StringComparison.OrdinalIgnoreCase))
				.Distinct (OperatingSystem.IsWindows () ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
				.ToArray ();
		} catch (JsonException) {
			Log.LogDebugMessage ("Ignoring invalid previous Gradle reference results '{0}' when preserving copied AAR paths.", cacheFile);
			return [];
		}
	}

	bool ReadReferenceOutputs ()
	{
		if (ReferenceCacheFile is not { Length: > 0 } cacheFile) {
			return true;
		}
		var path = TaskEnvironment.GetAbsolutePath (cacheFile);
		if (!File.Exists (path)) {
			return InvalidReferenceOutputs (cacheFile, path);
		}
		try {
			var outputs = JsonSerializer.Deserialize<ReferenceOutput []> (File.ReadAllBytes (path));
			if (outputs is not null && outputs.All (IsValidReferenceOutput)) {
				ReferenceOutputs = outputs.OfType<ReferenceOutput> ().SelectMany (CreateReferenceItems).ToArray ();
				return true;
			}
		} catch (JsonException) {
		}
		return InvalidReferenceOutputs (cacheFile, path);
	}

	bool InvalidReferenceOutputs (string cacheFile, string path)
	{
		if (DesignTimeBuild) {
			Log.LogDebugMessage ("Ignoring invalid or stale Gradle reference results '{0}'.", path);
			return true;
		}
		Log.LogCodedError ("XAGRDL1002", Properties.Resources.XAGRDL1002, cacheFile);
		return false;
	}

	static ITaskItem CreateReferenceItem (ReferenceOutput output)
	{
		var item = new TaskItem (output.Path);
		item.SetMetadata ("_AndroidGradleDependencyArtifact", output.Artifact);
		item.SetMetadata ("_AndroidGradleUpstreamBindingVersion", output.BindingVersion);
		return item;
	}

	static ITaskItem [] CreateReferenceItems (ReferenceOutput output)
	{
		if (output.IsAarCopyOnly) {
			return [new TaskItem (output.Path)];
		}
		var items = new List<ITaskItem> { CreateReferenceItem (output) };
		if (output.CopiedPath is { Length: > 0 } copiedPath) {
			items.Add (new TaskItem (copiedPath));
		}
		return items.ToArray ();
	}

	bool IsValidReferenceOutput (ReferenceOutput output)
	{
		if (output is null || output.Path is not { Length: > 0 } outputPath || !Path.IsPathFullyQualified (outputPath)) {
			return false;
		}
		if (output.IsAarCopyOnly) {
			return Path.GetExtension (outputPath).Equals (".aar", StringComparison.OrdinalIgnoreCase);
		}
		return output.Artifact is { Length: > 0 } artifact && output.BindingVersion is not null &&
			File.Exists (TaskEnvironment.GetAbsolutePath (outputPath)) &&
			Artifact.TryParse (artifact, allowClassifier: true, out _) &&
			(output.CopiedPath is not { Length: > 0 } copiedPath ||
				Path.IsPathFullyQualified (copiedPath) && Path.GetExtension (copiedPath).Equals (".aar", StringComparison.OrdinalIgnoreCase));
	}

	List<DependencyOutput>? ReadDependencies (string manifest)
	{
		if (!File.Exists (TaskEnvironment.GetAbsolutePath (manifest))) {
			return null;
		}
		try {
			using var document = JsonDocument.Parse (File.ReadAllBytes (TaskEnvironment.GetAbsolutePath (manifest)));
			var root = document.RootElement;
			if (root.ValueKind != JsonValueKind.Object ||
					!root.TryGetProperty ("schemaVersion", out var version) || version.GetInt32 () != SchemaVersion ||
					!root.TryGetProperty ("outputs", out var outputs) || outputs.ValueKind != JsonValueKind.Array) {
				return null;
			}
			var dependencies = new List<DependencyOutput> ();
			foreach (var output in outputs.EnumerateArray ()) {
				if (output.ValueKind != JsonValueKind.Object ||
						!output.TryGetProperty ("origin", out var origin) || origin.GetString () != "dependency" ||
						!output.TryGetProperty ("path", out var p) || p.GetString () is not string path || !Path.IsPathFullyQualified (path) ||
						!output.TryGetProperty ("kind", out var k) || k.GetString () is not ("jar" or "aar") ||
						!string.Equals (Path.GetExtension (path), $".{k.GetString ()}", StringComparison.OrdinalIgnoreCase) ||
						!output.TryGetProperty ("javaArtifact", out var javaArtifact) || !Artifact.TryParse (javaArtifact.GetString (), allowClassifier: true, out var artifact) ||
						!output.TryGetProperty ("bind", out var bind) || !File.Exists (TaskEnvironment.GetAbsolutePath (path))) {
					return null;
				}
				dependencies.Add (new (path, artifact, bind.GetBoolean ()));
			}
			return dependencies;
		} catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException) {
			return null;
		}
	}

	static List<(string Path, string Kind)>? Read (string results, TaskEnvironment environment)
	{
		try {
			using var document = JsonDocument.Parse (File.ReadAllBytes (environment.GetAbsolutePath (results)));
			var root = document.RootElement;
			if (root.ValueKind != JsonValueKind.Object ||
					!root.TryGetProperty ("schemaVersion", out var version) || version.ValueKind != JsonValueKind.Number || version.GetInt32 () != SchemaVersion ||
					!root.TryGetProperty ("outputs", out var outputs) || outputs.ValueKind != JsonValueKind.Array) {
				return null;
			}
			var list = new List<(string, string)> ();
			foreach (var output in outputs.EnumerateArray ()) {
				if (output.ValueKind != JsonValueKind.Object ||
						!output.TryGetProperty ("path", out var p) || p.ValueKind != JsonValueKind.String ||
						!output.TryGetProperty ("kind", out var k) || k.ValueKind != JsonValueKind.String) {
					return null;
				}
				string path = p.GetString () ?? "";
				string kind = k.GetString () ?? "";
				if ((kind != "aar" && kind != "apk") || !Path.IsPathFullyQualified (path) || !File.Exists (environment.GetAbsolutePath (path))) {
					return null;
				}
				list.Add ((path, kind));
			}
			return list;
		} catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException) {
			return null;
		}
	}

	/// <summary>
	/// Writes a results file that lists the .aar and .apk files in the Gradle output directories.
	/// </summary>
	internal static void Write (string results, string outputPath, TaskEnvironment environment)
	{
		var files = new List<string> ();
		foreach (string relativeDirectory in new [] { "outputs", Path.Combine ("root-build", "outputs"), "projects" }) {
			var directory = environment.GetAbsolutePath (Path.Combine (outputPath, relativeDirectory));
			if (!Directory.Exists (directory)) {
				continue;
			}
			foreach (string file in Directory.EnumerateFiles (directory, "*", SearchOption.AllDirectories)) {
				string extension = Path.GetExtension (file);
				if (!extension.Equals (".aar", StringComparison.OrdinalIgnoreCase) && !extension.Equals (".apk", StringComparison.OrdinalIgnoreCase)) {
					continue;
				}
				// Below projects/, only use files in a module's outputs/ directory, not its intermediates.
				string relative = Path.GetRelativePath (outputPath, file);
				if (relative.Split (Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains ("outputs")) {
					files.Add (file);
				}
			}
		}
		files.Sort (StringComparer.Ordinal);
		WriteFiles (results, files, environment);
	}

	internal static void WriteFiles (string results, IEnumerable<string> files, TaskEnvironment environment)
	{
		using var stream = new MemoryStream ();
		using (var writer = new Utf8JsonWriter (stream, new JsonWriterOptions { Indented = true })) {
			writer.WriteStartObject ();
			writer.WriteNumber ("schemaVersion", SchemaVersion);
			writer.WriteStartArray ("outputs");
			foreach (string file in files) {
				writer.WriteStartObject ();
				writer.WriteString ("path", file);
				writer.WriteString ("kind", Path.GetExtension (file).TrimStart ('.').ToLowerInvariant ());
				writer.WriteEndObject ();
			}
			writer.WriteEndArray ();
			writer.WriteEndObject ();
		}
		Files.CopyIfStreamChanged (stream, environment.GetAbsolutePath (results), environment);
	}
}
