using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.Writer;
using dnSpy.AsmEditor.Commands;
using dnSpy.AsmEditor.Compiler;
using dnSpy.AsmEditor.SaveModule;
using dnSpy.AsmEditor.UndoRedo;
using dnSpy.Contracts.AsmEditor.Compiler;
using dnSpy.Contracts.Decompiler;
using dnSpy.Contracts.Documents;
using dnSpy.Contracts.Documents.TreeView;
using Microsoft.VisualStudio.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace dnSpy.AsmEditor.Agent {
	sealed class ApprovalRequest {
		public string Tool { get; set; } = "";
		public string Target { get; set; } = "";
		public string Strategy { get; set; } = "";
		public string BackupId { get; set; } = "";
		public string Preview { get; set; } = "";
	}

	/// <summary>
	/// Core agent tool implementation. Every edit/decompile/compile goes through dnSpy's own
	/// services: IDecompiler (ILSpy engine), EditCodeVMCreator / ILanguageCompiler (Roslyn),
	/// ModuleImporter, IUndoCommandService and SaveModuleOptionsVM (dnlib writer).
	///
	/// UI-affecting work is scheduled via BeginInvoke on the WPF dispatcher and awaited
	/// asynchronously; the dispatcher message loop is never blocked by a nested frame.
	/// </summary>
	sealed class AgentDnSpyBridge {
		readonly AgentConfig config;
		readonly AgentEventBus events;
		readonly AgentBackupManager backups;
		readonly IAppService appService;
		readonly EditCodeVMCreator editCodeVMCreator;
		readonly Lazy<IUndoCommandService> undoCommandService;
		readonly Lazy<IAddUpdatedNodesHelperProvider> addUpdatedNodesHelperProvider;
		readonly Lazy<IMmapDisabler> mmapDisabler;

		public Func<ApprovalRequest, bool>? ApprovalCallback { get; set; }

		public AgentDnSpyBridge(AgentConfig config, AgentEventBus events, AgentBackupManager backups,
			IAppService appService, EditCodeVMCreator editCodeVMCreator,
			Lazy<IUndoCommandService> undoCommandService,
			Lazy<IAddUpdatedNodesHelperProvider> addUpdatedNodesHelperProvider,
			Lazy<IMmapDisabler> mmapDisabler) {
			this.config = config;
			this.events = events;
			this.backups = backups;
			this.appService = appService;
			this.editCodeVMCreator = editCodeVMCreator;
			this.undoCommandService = undoCommandService;
			this.addUpdatedNodesHelperProvider = addUpdatedNodesHelperProvider;
			this.mmapDisabler = mmapDisabler;
		}

		#region Async dispatch

		public async Task<object> DispatchAsync(string method, JObject? args) {
			args ??= new JObject();
			events.Log("info", "tool", $"-> {method}");
			try {
				object result = method switch {
					"get_status" => await RunOnUiAsync(() => Task.FromResult(GetStatus())),
					"list_assemblies" => await RunOnUiAsync(() => Task.FromResult(ListAssembliesCore())),
					"open_assembly" => await RunOnUiAsync(() => Task.FromResult(OpenAssemblyCore(Str(args, "path")))),
					"get_active_context" => await RunOnUiAsync(() => Task.FromResult(GetActiveContextCore())),
					// SearchScope() walks appService.DocumentTreeView.GetAllModuleNodes(), a
					// Dispatcher-affine object. Running these on the HTTP listener thread
					// intermittently threw "The calling thread cannot access this object
					// because a different thread owns it" while dnSpy was still creating
					// sibling nodes for newly loaded references.
					"search_types" => await RunOnUiAsync(() => Task.FromResult(SearchTypes(Str(args, "assembly"), Str(args, "query"), Int(args, "limit", 100)))),
					"search_strings" => await RunOnUiAsync(() => Task.FromResult(SearchStrings(Str(args, "assembly"), Str(args, "query"), Int(args, "limit", 100)))),
					"search_members" => await RunOnUiAsync(() => Task.FromResult(SearchMembers(Str(args, "assembly"), Str(args, "query"), Int(args, "limit", 100)))),
					"find_references" => await RunOnUiAsync(() => Task.FromResult(FindReferencesCore(Str(args, "assembly"), Str(args, "type"), Str(args, "member"), Int(args, "limit", 100)))),
					"decompile_type" => await RunOnUiAsync(() => Task.FromResult(DecompileTypeCore(Str(args, "assembly"), Str(args, "type"), Bool(args, "include_hidden", false)))),
					"decompile_method" => await DecompileMethodAsync(Str(args, "assembly"), Str(args, "type"), Str(args, "method"), Str(args, "token")),
					"get_method_il" => await RunOnUiAsync(() => Task.FromResult(GetMethodIlCore(Str(args, "assembly"), Str(args, "type"), Str(args, "method"), Str(args, "token")))),
					"edit_method_csharp" => await EditMethodCSharpAsync(args),
					"edit_class_csharp" => await EditClassCSharpAsync(args),
					"patch_il" => await PatchIlAsync(args),
					"list_backups" => new { backups = backups.List(Int(args, "limit", 100)) },
					"get_backup" => GetBackup(Str(args, "backup_id")),
					"restore_backup" => await RestoreBackupAsync(Str(args, "backup_id"), Bool(args, "confirm", true)),
					"reload_assembly" => await ReloadAssemblyDispatchAsync(Str(args, "assembly")),
					"get_tool_schemas" => AgentToolSchemas.GetAll(),
					_ => throw new InvalidOperationException("Unknown tool: " + method),
				};
				events.Log("info", "tool", $"<- {method} OK");
				return result;
			}
			catch (Exception ex) {
				events.Log("error", "tool", $"<- {method} FAILED: {ex.Message}");
				return new { error = ex.GetType().Name + ": " + ex.Message, tool = method, success = false };
			}
		}

		static string? Str(JObject a, string k) => a.TryGetValue(k, out var v) && v.Type != JTokenType.Null ? v.ToString() : null;
		static bool Bool(JObject a, string k, bool def = false) => a.TryGetValue(k, out var v) && (v.Type == JTokenType.Boolean || v.Type == JTokenType.String) ? v.Value<bool?>() ?? def : def;
		static int Int(JObject a, string k, int def) => a.TryGetValue(k, out var v) && v.Type == JTokenType.Integer ? v.Value<int>() : def;

		static Task<T> RunOnUiAsync<T>(Func<Task<T>> func) {
			var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
			var dispatcher = Application.Current?.Dispatcher;
			if (dispatcher is null)
				return Task.Run(func);
			dispatcher.BeginInvoke(new Action(async () => {
				try { tcs.TrySetResult(await func()); }
				catch (Exception ex) { tcs.TrySetException(ex); }
			}), DispatcherPriority.Normal);
			return tcs.Task;
		}

		static async Task WaitForPropertyAsync(INotifyPropertyChanged vm, string propertyName, Func<bool> condition, string what, int timeoutSeconds = 90) {
			if (condition())
				return;
			var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			PropertyChangedEventHandler? handler = null;
			handler = (s, e) => {
				if ((string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == propertyName) && condition()) {
					vm.PropertyChanged -= handler;
					tcs.TrySetResult(true);
				}
			};
			vm.PropertyChanged += handler;
			var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds)));
			if (completed != tcs.Task) {
				vm.PropertyChanged -= handler;
				throw new TimeoutException("Timed out waiting for " + what);
			}
		}

		#endregion

		#region Resolution

		IEnumerable<ModuleDocumentNode> Modules() => appService.DocumentTreeView.GetAllModuleNodes();

		ModuleDocumentNode FindModule(string? name) {
			var mods = Modules().ToArray();
			if (mods.Length == 0)
				throw new InvalidOperationException("No assemblies are loaded in dnSpy. Use open_assembly first.");
			if (string.IsNullOrEmpty(name)) {
				var sel = appService.DocumentTreeView.TreeView.SelectedItem as DocumentTreeNodeData;
				var selMod = sel?.GetModuleNode();
				if (selMod is not null)
					return selMod;
				return mods.FirstOrDefault(m => !m.Document.IsAutoLoaded) ?? mods[0];
			}
			string n = name!;
			var doc = mods.FirstOrDefault(m => string.Equals(m.Document.Filename, n, StringComparison.OrdinalIgnoreCase));
			if (doc is not null) return doc;
			doc = mods.FirstOrDefault(m => string.Equals(m.Document.ModuleDef?.Name?.String, n, StringComparison.OrdinalIgnoreCase)
				|| string.Equals(m.Document.ModuleDef?.Assembly?.Name?.String, n, StringComparison.OrdinalIgnoreCase));
			if (doc is not null) return doc;
			doc = mods.FirstOrDefault(m => (m.Document.Filename ?? "").IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0
				|| (m.Document.ModuleDef?.FullName ?? "").IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0);
			if (doc is not null) return doc;
			throw new InvalidOperationException($"Assembly '{n}' not found. Loaded: " + string.Join(", ", mods.Select(m => m.Document.ModuleDef?.Name?.String ?? "?")));
		}

		static TypeDef? FindType(ModuleDef module, string? typeName) {
			if (string.IsNullOrEmpty(typeName))
				return null;
			var all = module.GetTypes().ToArray();
			string t = typeName!;
			return all.FirstOrDefault(x => string.Equals(x.FullName, t, StringComparison.Ordinal))
				?? all.FirstOrDefault(x => x.Name == t)
				?? all.FirstOrDefault(x => x.FullName.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0)
				?? all.FirstOrDefault(x => x.Name.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0);
		}

		static MethodDef? FindMethod(ModuleDef module, string? typeName, string? methodName, string? token) {
			if (!string.IsNullOrEmpty(token)) {
				string tok = token!.Trim();
				if (tok.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
					tok = tok.Substring(2);
				if (uint.TryParse(tok, System.Globalization.NumberStyles.HexNumber, null, out uint raw)) {
					var resolved = module.ResolveToken(raw);
					if (resolved is MethodDef md)
						return md;
				}
			}
			var type = FindType(module, typeName);
			if (type is null)
				return null;
			if (string.IsNullOrEmpty(methodName))
				return type.Methods.FirstOrDefault();
			var methods = type.Methods.ToArray();
			return methods.FirstOrDefault(m => m.Name == methodName)
				?? methods.FirstOrDefault(m => m.FullName.IndexOf(methodName!, StringComparison.OrdinalIgnoreCase) >= 0);
		}

		#endregion

		#region Inspection tools

		object GetStatus() {
			var mods = Modules().ToArray();
			var targets = LikelyTargets();
			return new {
				ready = true,
				dnSpyVersion = "dnSpyExWithAgent 6.6.0",
				loadedAssemblies = mods.Length,
				targetAssemblies = targets.Length,
				autoLoadedDependencies = mods.Length - targets.Length,
				likelyTargets = targets.Select(m => m.Document.ModuleDef?.Name?.String ?? "").ToArray(),
				scopeHint = "Pass one of likelyTargets as the 'assembly' argument in every search/decompile/edit call. dnSpy loads dependencies as sibling nodes; never search or edit them unless you explicitly use assembly='*'.",
				backupsDir = config.BackupsDir,
				requireApproval = config.RequireApproval,
				autoSave = config.AutoSaveAfterEdit,
				decompiler = appService.DecompilerService.Decompiler.GenericNameUI,
				pythonRuntime = File.Exists(config.PythonExe),
			};
		}

		object ListAssembliesCore() {
			var mods = Modules().ToArray();
			var targets = new HashSet<ModuleDocumentNode>(LikelyTargets());
			var loaded = new HashSet<string>(mods.Select(AssemblyName).Where(s => s.Length > 0), StringComparer.OrdinalIgnoreCase);
			var refCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			foreach (var m in mods) {
				foreach (var ar in m.Document.ModuleDef?.GetAssemblyRefs() ?? Enumerable.Empty<AssemblyRef>()) {
					string n = ar.Name?.String ?? "";
					if (loaded.Contains(n))
						refCount[n] = refCount.TryGetValue(n, out int c) ? c + 1 : 1;
				}
			}
			return mods.Select(m => {
				var mod = m.Document.ModuleDef;
				string name = AssemblyName(m);
				return new {
					name = mod?.Name?.String ?? "",
					assembly = name,
					filename = m.Document.Filename ?? "",
					location = mod?.Location ?? "",
					types = mod?.GetTypes().Count() ?? 0,
					isAutoLoaded = m.Document.IsAutoLoaded,
					isLikelyTarget = targets.Contains(m),
					referencedBy = refCount.TryGetValue(name, out int c) ? c : 0,
					isModified = undoCommandService.Value.IsModified(undoCommandService.Value.GetUndoObject(m.Document)!),
				};
			}).ToArray();
		}

		static string AssemblyName(ModuleDocumentNode m) => m.Document.ModuleDef?.Assembly?.Name?.String ?? "";

		// dnSpy opens one dll and ALSO creates sibling document nodes for every resolved
		// reference (mscorlib, UnityEngine.*, ...). Those siblings are NOT flagged
		// IsAutoLoaded, so the only reliable way to find real targets is the reference
		// graph: a target is an assembly that no other loaded assembly references.
		ModuleDocumentNode[] LikelyTargets() {
			var all = Modules().ToArray();
			var loaded = new HashSet<string>(all.Select(AssemblyName).Where(s => s.Length > 0), StringComparer.OrdinalIgnoreCase);
			var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var m in all) {
				var md = m.Document.ModuleDef;
				if (md is null) continue;
				foreach (var ar in md.GetAssemblyRefs()) {
					if (loaded.Contains(ar.Name?.String ?? ""))
						referenced.Add(ar.Name!.String);
				}
			}
			return all.Where(m => {
				string n = AssemblyName(m);
				return n.Length > 0 && !referenced.Contains(n);
			}).ToArray();
		}

		(ModuleDocumentNode[] mods, string scope, string[] searched, string[] skipped) SearchScope(string? assembly) {
			var all = Modules().ToArray();
			ModuleDocumentNode[] mods;
			string scope;
			if (string.IsNullOrEmpty(assembly)) {
				mods = LikelyTargets();
				scope = "likely target assemblies (reference-graph roots; dnSpy loads dependencies as sibling nodes)";
				if (mods.Length == 0) {
					mods = all.Take(1).ToArray();
					scope = "fallback (could not infer targets from the reference graph)";
				}
			}
			else if (assembly == "*" || string.Equals(assembly, "all", StringComparison.OrdinalIgnoreCase)) {
				mods = all;
				scope = "all loaded assemblies (including dependencies)";
			}
			else {
				mods = new[] { FindModule(assembly) };
				scope = "explicit assembly: " + assembly;
			}
			var names = mods.Select(m => m.Document.ModuleDef?.Name?.String ?? "?").ToArray();
			var skipped = all.Where(m => !mods.Contains(m)).Select(m => m.Document.ModuleDef?.Name?.String ?? "?").ToArray();
			return (mods, scope, names, skipped);
		}

		object OpenAssemblyCore(string? path) {
			if (string.IsNullOrWhiteSpace(path))
				throw new ArgumentException("path is required");
			string full = Path.GetFullPath(path);
			if (!File.Exists(full))
				throw new FileNotFoundException("Assembly not found", full);
			var doc = appService.DocumentTreeView.DocumentService.TryGetOrCreate(DsDocumentInfo.CreateDocument(full), isAutoLoaded: false);
			if (doc is null)
				throw new InvalidOperationException("dnSpy could not load " + full);
			events.Log("info", "dnspy", $"Opened {full}");
			var targets = LikelyTargets();
			return new {
				opened = true, filename = doc.Filename, name = doc.ModuleDef?.Name?.String,
				likelyTargets = targets.Select(m => m.Document.ModuleDef?.Name?.String ?? "").ToArray(),
				hint = "dnSpy also created sibling nodes for resolved references. Pass an explicit 'assembly' name (e.g. this 'name') in every later search/decompile/edit call.",
			};
		}

		object GetActiveContextCore() {
			var sel = appService.DocumentTreeView.TreeView.SelectedItem as DocumentTreeNodeData;
			var modNode = sel?.GetModuleNode()
				?? Modules().FirstOrDefault(m => !m.Document.IsAutoLoaded)
				?? Modules().FirstOrDefault();
			return new {
				selected = sel?.ToString() ?? "",
				assembly = modNode?.Document.ModuleDef?.Name?.String ?? "",
				filename = modNode?.Document.Filename ?? "",
				isAutoLoaded = modNode?.Document.IsAutoLoaded ?? false,
				isLikelyTarget = modNode is not null && LikelyTargets().Contains(modNode),
				token = (sel as dnSpy.Contracts.TreeView.IMDTokenNode)?.Reference?.MDToken.Raw.ToString("X8") ?? "",
			};
		}

		object SearchTypes(string? assembly, string? query, int limit) {
			if (string.IsNullOrEmpty(query))
				throw new ArgumentException("query is required");
			var (mods, scope, searched, skipped) = SearchScope(assembly);
			var results = new List<object>();
			foreach (var m in mods) {
				foreach (var t in m.Document.ModuleDef?.GetTypes() ?? Enumerable.Empty<TypeDef>()) {
					if (t.FullName.IndexOf(query!, StringComparison.OrdinalIgnoreCase) >= 0) {
						results.Add(new { assembly = m.Document.ModuleDef?.Name?.String, type = t.FullName, token = t.MDToken.Raw.ToString("X8"), methods = t.Methods.Count });
						if (results.Count >= limit) break;
					}
				}
				if (results.Count >= limit) break;
			}
			return new { query, scope, searched_assemblies = searched, skipped_assemblies = skipped, count = results.Count, results, hint = results.Count == 0 ? "No type name matches. Type/method/field NAMES are metadata; use search_types with another keyword, or decompile_type on a known type. search_strings only finds ldstr literals." : "Next: decompile_type(type=<one of these>) to read the code, or find_references(member=...) to find usage sites. Do not repeat this query." };
		}

		object SearchStrings(string? assembly, string? query, int limit) {
			if (string.IsNullOrEmpty(query))
				throw new ArgumentException("query is required");
			var (mods, scope, searched, skipped) = SearchScope(assembly);
			var results = new List<object>();
			object MakeResult() => new { query, scope, searched_assemblies = searched, skipped_assemblies = skipped, count = results.Count, results, hint = results.Count == 0 ? "No ldstr literal contains this substring. Class/method/field names are NOT searched here; use search_types instead. Do not repeat the same query." : "" };
			foreach (var m in mods) {
				foreach (var t in m.Document.ModuleDef?.GetTypes() ?? Enumerable.Empty<TypeDef>()) {
					foreach (var method in t.Methods) {
						if (!method.HasBody) continue;
						foreach (var instr in method.Body.Instructions) {
							if (instr.Operand is string s && s.IndexOf(query!, StringComparison.OrdinalIgnoreCase) >= 0) {
								results.Add(new { assembly = m.Document.ModuleDef?.Name?.String, type = t.FullName, method = method.Name.String, token = method.MDToken.Raw.ToString("X8"), value = s });
								if (results.Count >= limit) return MakeResult();
							}
						}
					}
				}
			}
			return MakeResult();
		}

		// Type/method/field names are metadata, not ldstr literals. Give the agent a
		// real second path so a failed search_strings doesn't turn into a retry loop.
		object SearchMembers(string? assembly, string? query, int limit) {
			if (string.IsNullOrEmpty(query))
				throw new ArgumentException("query is required");
			var (mods, scope, searched, skipped) = SearchScope(assembly);
			var results = new List<object>();
			foreach (var m in mods) {
				foreach (var t in m.Document.ModuleDef?.GetTypes() ?? Enumerable.Empty<TypeDef>()) {
					foreach (var f in t.Fields) {
						if (f.Name.String.IndexOf(query!, StringComparison.OrdinalIgnoreCase) >= 0) {
							results.Add(new { assembly = m.Document.ModuleDef?.Name?.String, kind = "field", type = t.FullName, member = f.Name.String, token = f.MDToken.Raw.ToString("X8") });
							if (results.Count >= limit) break;
						}
					}
					if (results.Count >= limit) break;
					foreach (var p in t.Properties) {
						if (p.Name.String.IndexOf(query!, StringComparison.OrdinalIgnoreCase) >= 0) {
							results.Add(new { assembly = m.Document.ModuleDef?.Name?.String, kind = "property", type = t.FullName, member = p.Name.String, token = p.MDToken.Raw.ToString("X8") });
							if (results.Count >= limit) break;
						}
					}
					if (results.Count >= limit) break;
					foreach (var method in t.Methods) {
						if (method.Name.String.IndexOf(query!, StringComparison.OrdinalIgnoreCase) >= 0) {
							results.Add(new { assembly = m.Document.ModuleDef?.Name?.String, kind = "method", type = t.FullName, member = method.Name.String, token = method.MDToken.Raw.ToString("X8") });
							if (results.Count >= limit) break;
						}
					}
					if (results.Count >= limit) break;
				}
				if (results.Count >= limit) break;
			}
			return new { query, scope, searched_assemblies = searched, skipped_assemblies = skipped, count = results.Count, results,
				hint = results.Count == 0
					? "No member name matches. Try a shorter keyword or decompile_type on a known type."
					: "These are NAME matches only, not call sites. Next: decompile_method(type=..., method=...) to read the body, or find_references(member=...) to find who calls/uses it. Do not repeat this query." };
		}

		// Metadata name searches only tell you something EXISTS. To answer "where is the
		// gallery entry point" / "who unlocks this" you need usage sites, so scan every
		// method body's IL operands (IMethod / IField) for references to the member.
		object FindReferencesCore(string? assembly, string? declaringType, string? member, int limit) {
			if (string.IsNullOrEmpty(member))
				throw new ArgumentException("member is required: method or field name to find usages of");
			var (mods, scope, searched, skipped) = SearchScope(assembly);
			var results = new List<object>();
			foreach (var m in mods) {
				var md = m.Document.ModuleDef;
				if (md is null) continue;
				foreach (var t in md.GetTypes()) {
					foreach (var method in t.Methods) {
						if (!method.HasBody) continue;
						foreach (var instr in method.Body.Instructions) {
							string? hit = null;
							string? decl = null;
							switch (instr.Operand) {
							case IMethod im: hit = im.Name.String; decl = im.DeclaringType?.FullName; break;
							case IField iff: hit = iff.Name.String; decl = iff.DeclaringType?.FullName; break;
							}
							if (hit is null || hit.IndexOf(member!, StringComparison.OrdinalIgnoreCase) < 0) continue;
							if (!string.IsNullOrEmpty(declaringType) && (decl ?? "").IndexOf(declaringType, StringComparison.OrdinalIgnoreCase) < 0) continue;
							results.Add(new {
								assembly = md.Name.String,
								caller_type = t.FullName,
								caller_method = method.Name.String,
								caller_token = method.MDToken.Raw.ToString("X8"),
								il_offset = instr.Offset,
								opcode = instr.OpCode.Name,
								target = hit,
								target_type = decl ?? "",
							});
							if (results.Count >= limit) break;
						}
						if (results.Count >= limit) break;
					}
					if (results.Count >= limit) break;
				}
				if (results.Count >= limit) break;
			}
			return new {
				member, declaring_type = declaringType ?? "", scope, searched_assemblies = searched, skipped_assemblies = skipped,
				count = results.Count, results,
				hint = results.Count == 0
					? "No IL operand references this name. Verify the exact spelling with search_members, or use assembly='*' to include dependencies. Do not repeat this query."
					: "These are USAGE SITES (callers / field accesses), not the definition. The first caller is usually the UI entry point. Next: decompile_method(caller_type, caller_method) to read the surrounding logic, then edit if needed.",
			};
		}

		object DecompileTypeCore(string? assembly, string? typeName, bool includeHidden) {
			var mod = FindModule(assembly);
			var type = FindType(mod.Document.ModuleDef!, typeName) ?? throw new InvalidOperationException("Type not found: " + typeName);
			var output = new StringBuilderDecompilerOutput();
			var ctx = new DecompilationContext { CalculateILSpans = true };
			var options = new DecompileTypeMethods(output, ctx, type) { DecompileHidden = includeHidden, ShowAll = true };
			appService.DecompilerService.Decompiler.Decompile(DecompilationType.TypeMethods, options);
			return new {
				assembly = mod.Document.ModuleDef!.Name.String,
				type = type.FullName,
				token = type.MDToken.Raw.ToString("X8"),
				decompiler = appService.DecompilerService.Decompiler.GenericNameUI,
				code = output.ToString(),
			};
		}

		async Task<object> DecompileMethodAsync(string? assembly, string? typeName, string? methodName, string? token) {
			return await RunOnUiAsync(async () => {
				var mod = FindModule(assembly);
				var method = FindMethod(mod.Document.ModuleDef!, typeName, methodName, token) ?? throw new InvalidOperationException("Method not found");
				string code = await DecompileEditableMethodAsync(method);
				return new {
					assembly = mod.Document.ModuleDef!.Name.String,
					type = method.DeclaringType?.FullName,
					method = method.Name.String,
					token = method.MDToken.Raw.ToString("X8"),
					decompiler = appService.DecompilerService.Decompiler.GenericNameUI,
					code,
				};
			});
		}

		async Task<string> DecompileEditableMethodAsync(MethodDef method) {
			using var vm = editCodeVMCreator.CreateEditMethodCode(method, Array.Empty<MethodSourceStatement>());
			await WaitForPropertyAsync(vm, nameof(vm.HasDecompiled), () => vm.HasDecompiled, "decompile method");
			return vm.Documents.FirstOrDefault()?.TextView.TextSnapshot.GetText() ?? "";
		}

		async Task<string> DecompileEditableClassAsync(IMemberDef def) {
			using var vm = editCodeVMCreator.CreateEditClass(def, Array.Empty<MethodSourceStatement>());
			await WaitForPropertyAsync(vm, nameof(vm.HasDecompiled), () => vm.HasDecompiled, "decompile class");
			return vm.Documents.FirstOrDefault()?.TextView.TextSnapshot.GetText() ?? "";
		}

		object GetMethodIlCore(string? assembly, string? typeName, string? methodName, string? token) {
			var mod = FindModule(assembly);
			var method = FindMethod(mod.Document.ModuleDef!, typeName, methodName, token) ?? throw new InvalidOperationException("Method not found");
			if (!method.HasBody)
				return new { assembly = mod.Document.ModuleDef!.Name.String, type = method.DeclaringType?.FullName, method = method.Name.String, token = method.MDToken.Raw.ToString("X8"), hasBody = false, instructions = Array.Empty<object>() };
			var instrs = method.Body.Instructions.Select((ins, i) => new {
				index = i,
				offset = ins.Offset,
				opcode = ins.OpCode.Name,
				operand = ins.Operand?.ToString() ?? "",
				operandType = ins.Operand?.GetType().Name ?? "",
			}).ToArray();
			return new {
				assembly = mod.Document.ModuleDef!.Name.String,
				type = method.DeclaringType?.FullName,
				method = method.Name.String,
				token = method.MDToken.Raw.ToString("X8"),
				hasBody = true,
				maxStack = method.Body.MaxStack,
				localCount = method.Body.Variables.Count,
				instructions = instrs,
			};
		}

		#endregion

		#region C# editing via dnSpy's own Roslyn compiler

		async Task<object> EditMethodCSharpAsync(JObject args) {
			string? asm = Str(args, "assembly");
			string? typeName = Str(args, "type");
			string? methodName = Str(args, "method");
			string? token = Str(args, "token");
			string code = Str(args, "code") ?? throw new ArgumentException("code is required");
			bool save = Bool(args, "save", config.AutoSaveAfterEdit);
			string reason = Str(args, "reason") ?? "Agent C# method edit";

			return await RunOnUiAsync(async () => {
				var mod = FindModule(asm);
				var method = FindMethod(mod.Document.ModuleDef!, typeName, methodName, token) ?? throw new InvalidOperationException("Method not found");
				await DecompileEditableMethodAsync(method);
				var backup = PrepareBackup(mod, method.DeclaringType?.FullName ?? "", method.Name.String, method.MDToken.Raw.ToString("X8"), "csharp", reason, null);
				if (!AskApproval("edit_method_csharp", $"{mod.Document.ModuleDef!.Name.String}::{method.DeclaringType?.FullName}.{method.Name.String}", "csharp (dnSpy Roslyn)", backup.Id, code))
					return (object)new { success = false, canceled = true, backup_id = backup.Id, message = "Rejected by user" };

				var (diagnostics, importer) = await CompileEditableAsync(CompilationKind.EditMethod, method, code);
				if (importer is null)
					return (object)new {
						success = false,
						strategy = "csharp",
						backup_id = backup.Id,
						stage = "compile",
						diagnostics,
						message = "C# compilation failed. Original assembly is untouched. Consider edit_class_csharp or patch_il (with backup_id=" + backup.Id + ").",
					};

				undoCommandService.Value.Add(new EditMethodBodyCodeCommand(addUpdatedNodesHelperProvider, mod, importer));
				if (save)
					SaveModule(mod);
				string verified = await DecompileEditableMethodAsync(method);
				events.Log("info", "dnspy", $"Compiled and applied C# for {method.DeclaringType?.FullName}.{method.Name.String} (backup {backup.Id})");
				return (object)new {
					success = true,
					strategy = "csharp",
					backup_id = backup.Id,
					saved = save,
					assembly = mod.Document.ModuleDef!.Name.String,
					type = method.DeclaringType?.FullName,
					method = method.Name.String,
					token = method.MDToken.Raw.ToString("X8"),
					diagnostics,
					verified_code = verified,
				};
			});
		}

		async Task<object> EditClassCSharpAsync(JObject args) {
			string? asm = Str(args, "assembly");
			string? typeName = Str(args, "type");
			string code = Str(args, "code") ?? throw new ArgumentException("code is required");
			bool save = Bool(args, "save", config.AutoSaveAfterEdit);
			string reason = Str(args, "reason") ?? "Agent C# class edit";

			return await RunOnUiAsync(async () => {
				var mod = FindModule(asm);
				var type = FindType(mod.Document.ModuleDef!, typeName) ?? throw new InvalidOperationException("Type not found: " + typeName);
				await DecompileEditableClassAsync(type);
				var backup = PrepareBackup(mod, type.FullName, "*", type.MDToken.Raw.ToString("X8"), "csharp-class", reason, null);
				if (!AskApproval("edit_class_csharp", $"{mod.Document.ModuleDef!.Name.String}::{type.FullName}", "csharp-class (dnSpy Roslyn)", backup.Id, code))
					return (object)new { success = false, canceled = true, backup_id = backup.Id, message = "Rejected by user" };

				var (diagnostics, importer) = await CompileEditableAsync(CompilationKind.EditClass, type, code);
				if (importer is null)
					return (object)new {
						success = false, strategy = "csharp-class", backup_id = backup.Id, stage = "compile", diagnostics,
						message = "C# compilation failed. Original assembly is untouched. Use restore_backup if needed, or patch_il with backup_id=" + backup.Id,
					};

				undoCommandService.Value.Add(new EditClassCommand(addUpdatedNodesHelperProvider, mod, importer));
				if (save)
					SaveModule(mod);
				string verified = await DecompileEditableClassAsync(type);
				events.Log("info", "dnspy", $"Compiled and applied C# class {type.FullName} (backup {backup.Id})");
				return (object)new {
					success = true,
					strategy = "csharp-class",
					backup_id = backup.Id,
					saved = save,
					assembly = mod.Document.ModuleDef!.Name.String,
					type = type.FullName,
					diagnostics,
					verified_code = verified,
				};
			});
		}

		async Task<(object[] diagnostics, ModuleImporter? importer)> CompileEditableAsync(CompilationKind kind, IMemberDef def, string newCode) {
			using var vm = kind == CompilationKind.EditMethod
				? editCodeVMCreator.CreateEditMethodCode((MethodDef)def, Array.Empty<MethodSourceStatement>())
				: editCodeVMCreator.CreateEditClass(def, Array.Empty<MethodSourceStatement>());
			await WaitForPropertyAsync(vm, nameof(vm.HasDecompiled), () => vm.HasDecompiled, "decompile for compilation");
			var doc = vm.Documents.FirstOrDefault() ?? throw new InvalidOperationException("No decompiled code document");
			var textBuf = doc.TextView.TextBuffer;
			textBuf.Replace(new Span(0, textBuf.CurrentSnapshot.Length), newCode);

			var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			PropertyChangedEventHandler? handler = null;
			EventHandler? compiled = null;
			void Finish() {
				vm.PropertyChanged -= handler;
				vm.CodeCompiled -= compiled;
				tcs.TrySetResult(true);
			}
			handler = (s, e) => {
				if (e.PropertyName == nameof(vm.CanCompile) && vm.CanCompile)
					Finish();
			};
			compiled = (s, e) => Finish();
			vm.PropertyChanged += handler;
			vm.CodeCompiled += compiled;
			vm.CompileCode();
			var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(60)));
			vm.PropertyChanged -= handler;
			vm.CodeCompiled -= compiled;
			if (completed != tcs.Task)
				throw new TimeoutException("Timed out waiting for Roslyn compilation (CanCompile=" + vm.CanCompile + ", Diags=" + vm.Diagnostics.Count + ")");
			var diagnostics = vm.Diagnostics.Select(d => new {
				severity = d.Diagnostic.Severity.ToString(),
				id = d.Diagnostic.Id,
				description = d.Diagnostic.Description,
				file = d.Diagnostic.Filename,
				line = d.Diagnostic.LineLocationSpan?.StartLinePosition.Line + 1,
				character = d.Diagnostic.LineLocationSpan?.StartLinePosition.Character + 1,
			}).ToArray();
			return (diagnostics, vm.Result);
		}

		AgentBackupInfo PrepareBackup(ModuleDocumentNode mod, string typeName, string methodName, string token, string strategy, string reason, string[]? originalIl) {
			string filename = mod.Document.Filename ?? mod.Document.ModuleDef?.Location ?? "";
			if (string.IsNullOrEmpty(filename) || !File.Exists(filename))
				throw new InvalidOperationException("Assembly has no writable file on disk: " + filename);
			return backups.Create(filename, mod.Document.ModuleDef?.Name?.String ?? "", typeName, methodName, token, strategy, reason, originalIl);
		}

		bool AskApproval(string tool, string target, string strategy, string backupId, string preview) {
			if (!config.RequireApproval || ApprovalCallback is null)
				return true;
			var req = new ApprovalRequest {
				Tool = tool, Target = target, Strategy = strategy, BackupId = backupId,
				Preview = preview.Length > 6000 ? preview.Substring(0, 6000) + "\n... (truncated)" : preview,
			};
			bool ok = ApprovalCallback(req);
			events.Log(ok ? "info" : "warn", "approval", $"{(ok ? "Approved" : "Rejected")} {tool} on {target}");
			return ok;
		}

		void SaveModule(ModuleDocumentNode mod) {
			var doc = mod.Document;
			var filename = doc.Filename ?? doc.ModuleDef?.Location ?? "";
			if (string.IsNullOrEmpty(filename) || !File.Exists(filename))
				throw new InvalidOperationException("Cannot save: assembly has no file path");
			mmapDisabler.Value.Disable(new[] { filename });
			var optsVm = new SaveModuleOptionsVM(doc);
			var opts = optsVm.CreateWriterOptions();
			opts.WritePdb = false;
			opts.MetadataOptions.Flags |= MetadataFlags.RoslynSortInterfaceImpl;
			string tmp = filename + ".dnspyagent.tmp";
			try {
				if (opts is NativeModuleWriterOptions native && doc.ModuleDef is ModuleDefMD md)
					md.NativeWrite(tmp, native);
				else
					doc.ModuleDef!.Write(tmp, (ModuleWriterOptions)opts);
				File.Copy(tmp, filename, true);
			}
			finally {
				if (File.Exists(tmp))
					File.Delete(tmp);
			}
			appService.DocumentTabService.RefreshModifiedDocument(doc);
			mod.TreeNode.RefreshUI();
			events.Log("info", "dnspy", $"Saved module to {filename}");
		}

		#endregion

		#region IL bytecode fallback

		static OpCode? LookupOpCode(string name) {
			foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)) {
				if (f.FieldType == typeof(OpCode) && string.Equals(f.Name.Replace('_', '.'), name.Replace('_', '.'), StringComparison.OrdinalIgnoreCase))
					return (OpCode)f.GetValue(null)!;
			}
			return null;
		}

		static object? ConvertOperand(JToken? tok, Instruction[] instructions, MethodDef method) {
			if (tok is null || tok.Type == JTokenType.Null)
				return null;
			switch (tok.Type) {
			case JTokenType.Integer: return tok.Value<long>();
			case JTokenType.Float: return tok.Value<double>();
			case JTokenType.String:
				var s = tok.Value<string>() ?? "";
				if (int.TryParse(s, out int n) && !s.Contains("."))
					return n;
				return s;
			case JTokenType.Boolean: return tok.Value<bool>();
			case JTokenType.Array:
				var arr = (JArray)tok;
				if (arr.Count == 2 && arr[0].Type == JTokenType.String) {
					string kind = arr[0].Value<string>()!.ToLowerInvariant();
					if (kind == "instruction" && int.TryParse(arr[1].ToString(), out int idx) && idx >= 0 && idx < instructions.Length)
						return instructions[idx];
					if (kind == "local" && int.TryParse(arr[1].ToString(), out int li) && li >= 0 && li < method.Body.Variables.Count)
						return method.Body.Variables[li];
					if (kind == "arg" && int.TryParse(arr[1].ToString(), out int ai))
						return new Parameter(ai);
					if (kind == "method") {
						var m = FindMethod(method.Module, null, arr[1].ToString(), null);
						if (m is not null) return m;
					}
				}
				return arr.Select(x => x.ToString()).ToArray();
			default: return tok.ToString();
			}
		}

		static Instruction CreateInstruction(string opcodeName, JToken? operandTok, Instruction[] instructions, MethodDef method) {
			var op = LookupOpCode(opcodeName) ?? throw new InvalidOperationException("Unknown IL opcode: " + opcodeName);
			if (op.OperandType == OperandType.InlineNone)
				return Instruction.Create(op);
			var operand = ConvertOperand(operandTok, instructions, method);
			if (operand is null && op.OperandType != OperandType.InlineString)
				throw new InvalidOperationException($"Opcode {opcodeName} requires an operand");
			switch (op.OperandType) {
			case OperandType.ShortInlineBrTarget:
			case OperandType.InlineBrTarget:
				operand ??= instructions.LastOrDefault();
				return Instruction.Create(op, (Instruction)operand);
			case OperandType.ShortInlineI: return Instruction.Create(op, Convert.ToSByte(operand));
			case OperandType.InlineI: return Instruction.Create(op, Convert.ToInt32(operand));
			case OperandType.InlineI8: return Instruction.Create(op, Convert.ToInt64(operand));
			case OperandType.ShortInlineR: return Instruction.Create(op, Convert.ToSingle(operand));
			case OperandType.InlineR: return Instruction.Create(op, Convert.ToDouble(operand));
			case OperandType.InlineString: return Instruction.Create(op, operand as string ?? "");
			case OperandType.ShortInlineVar: return Instruction.Create(op, Convert.ToByte(operand));
			case OperandType.InlineVar: return Instruction.Create(op, Convert.ToUInt16(operand));
			case OperandType.InlineField:
				if (operand is IField f) return Instruction.Create(op, f);
				throw new InvalidOperationException($"Opcode {opcodeName} needs a field reference");
			case OperandType.InlineMethod:
				if (operand is IMethod m) return Instruction.Create(op, m);
				throw new InvalidOperationException($"Opcode {opcodeName} needs a method reference");
			case OperandType.InlineType:
				if (operand is ITypeDefOrRef t) return Instruction.Create(op, t);
				throw new InvalidOperationException($"Opcode {opcodeName} needs a type reference");
			case OperandType.InlineTok:
				if (operand is IMethod mtok) return Instruction.Create(op, mtok);
				if (operand is IField ftok) return Instruction.Create(op, ftok);
				if (operand is ITypeDefOrRef ttok) return Instruction.Create(op, ttok);
				throw new InvalidOperationException($"Opcode {opcodeName} needs a metadata token (method/field/type)");
			case OperandType.InlineSig:
				if (operand is MethodSig msig) return Instruction.Create(op, msig);
				throw new InvalidOperationException($"Opcode {opcodeName} needs a MethodSig");
			case OperandType.InlineSwitch:
				return Instruction.Create(op, Array.Empty<Instruction>());
			default:
				throw new InvalidOperationException("Unsupported operand type " + op.OperandType);
			}
		}

		static int EstimateMaxStack(IList<Instruction> instructions) {
			int depth = 0, max = 0;
			foreach (var ins in instructions) {
				var pop = ins.OpCode.StackBehaviourPop;
				var push = ins.OpCode.StackBehaviourPush;
				int p = pop switch {
					StackBehaviour.Pop0 => 0,
					StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
					StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or
					StackBehaviour.Popi_popi8 or StackBehaviour.Popi_popr4 or StackBehaviour.Popi_popr8 or
					StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
					StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_popi or
					StackBehaviour.Popref_popi_popi8 or StackBehaviour.Popref_popi_popr4 or
					StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_popref => 3,
					StackBehaviour.Varpop => 1,
					_ => 0,
				};
				int q = push switch {
					StackBehaviour.Push0 => 0,
					StackBehaviour.Push1 or StackBehaviour.Pushi or StackBehaviour.Pushi8 or
					StackBehaviour.Pushr4 or StackBehaviour.Pushr8 or StackBehaviour.Pushref => 1,
					StackBehaviour.Push1_push1 => 2,
					StackBehaviour.Varpush => 1,
					_ => 0,
				};
				depth = Math.Max(0, depth - p) + q;
				if (depth > max) max = depth;
			}
			return Math.Max(4, max + 2);
		}

		async Task<object> PatchIlAsync(JObject args) {
			string? asm = Str(args, "assembly");
			string? typeName = Str(args, "type");
			string? methodName = Str(args, "method");
			string? token = Str(args, "token");
			bool save = Bool(args, "save", config.AutoSaveAfterEdit);
			string reason = Str(args, "reason") ?? "Agent IL patch";
			var ops = args.TryGetValue("operations", out var opsTok) && opsTok is JArray arr ? arr : null;
			if (ops is null || ops.Count == 0)
				throw new ArgumentException("operations array is required");

			return await RunOnUiAsync(() => {
				var mod = FindModule(asm);
				var method = FindMethod(mod.Document.ModuleDef!, typeName, methodName, token) ?? throw new InvalidOperationException("Method not found");
				if (!method.HasBody)
					throw new InvalidOperationException("Method has no IL body");
				var origIl = method.Body.Instructions.Select(i => $"{i.Offset:X4}: {i.OpCode.Name} {i.Operand}").ToArray();
				var backup = PrepareBackup(mod, method.DeclaringType?.FullName ?? "", method.Name.String, method.MDToken.Raw.ToString("X8"), "il", reason, origIl);
				if (!AskApproval("patch_il", $"{mod.Document.ModuleDef!.Name.String}::{method.DeclaringType?.FullName}.{method.Name.String}", "il-bytecode", backup.Id,
					string.Join("\n", origIl) + "\n--- OPERATIONS ---\n" + ops.ToString(Formatting.Indented)))
					return Task.FromResult<object>(new { success = false, canceled = true, backup_id = backup.Id, message = "Rejected by user" });

				foreach (var opObj in ops) {
					string opName = opObj["op"]?.Value<string>()?.ToLowerInvariant() ?? throw new ArgumentException("operation missing 'op'");
					var list = method.Body.Instructions.ToList();
					switch (opName) {
					case "replace": {
						int idx = opObj["index"]?.Value<int>() ?? throw new ArgumentException("replace needs index");
						if (idx < 0 || idx >= list.Count) throw new ArgumentOutOfRangeException(nameof(idx));
						list[idx] = CreateInstruction(opObj["opcode"]?.Value<string>() ?? throw new ArgumentException("replace needs opcode"), opObj["operand"], list.ToArray(), method);
						method.Body.Instructions.Clear();
						foreach (var ins in list) method.Body.Instructions.Add(ins);
						break;
					}
					case "insert":
					case "insert_after": {
						int idx = opObj["index"]?.Value<int>() ?? -1;
						if (opName == "insert_after") idx++;
						if (idx < 0 || idx > list.Count) throw new ArgumentOutOfRangeException(nameof(idx));
						method.Body.Instructions.Insert(idx, CreateInstruction(opObj["opcode"]?.Value<string>() ?? throw new ArgumentException("insert needs opcode"), opObj["operand"], list.ToArray(), method));
						break;
					}
					case "remove": {
						int idx = opObj["index"]?.Value<int>() ?? throw new ArgumentException("remove needs index");
						if (idx < 0 || idx >= list.Count) throw new ArgumentOutOfRangeException(nameof(idx));
						method.Body.Instructions.RemoveAt(idx);
						break;
					}
					case "set_operand": {
						int idx = opObj["index"]?.Value<int>() ?? throw new ArgumentException("set_operand needs index");
						if (idx < 0 || idx >= list.Count) throw new ArgumentOutOfRangeException(nameof(idx));
						var old = list[idx];
						list[idx] = CreateInstruction(old.OpCode.Name, opObj["operand"], list.ToArray(), method);
						method.Body.Instructions.Clear();
						foreach (var ins in list) method.Body.Instructions.Add(ins);
						break;
					}
					case "replace_all": {
						var insArr = (JArray?)opObj["instructions"] ?? throw new ArgumentException("replace_all needs instructions");
						var created = insArr.Select(x => CreateInstruction(x["opcode"]?.Value<string>() ?? throw new ArgumentException("opcode"),
							x["operand"], list.ToArray(), method)).ToList();
						method.Body.Instructions.Clear();
						foreach (var ins in created) method.Body.Instructions.Add(ins);
						break;
					}
					default: throw new ArgumentException("Unknown IL op: " + opName);
					}
				}
				method.Body.MaxStack = (ushort)EstimateMaxStack(method.Body.Instructions);
				method.Body.UpdateInstructionOffsets();
				if (save)
					SaveModule(mod);
				events.Log("warn", "dnspy", $"IL patched {method.DeclaringType?.FullName}.{method.Name.String} (backup {backup.Id}, stack balance NOT verified)");
				return Task.FromResult<object>(new {
					success = true, strategy = "il", backup_id = backup.Id, saved = save,
					assembly = mod.Document.ModuleDef!.Name.String,
					type = method.DeclaringType?.FullName, method = method.Name.String,
					max_stack = method.Body.MaxStack,
					warning = "IL stack balance is estimated, not proven. Verify in runtime/debugger; use restore_backup with backup_id if invalid.",
					instructions = method.Body.Instructions.Select((i, idx) => new { index = idx, offset = i.Offset, opcode = i.OpCode.Name, operand = i.Operand?.ToString() ?? "" }).ToArray(),
				});
			});
		}

		#endregion

		#region Backup / reload tools

		object GetBackup(string? id) {
			if (string.IsNullOrEmpty(id))
				throw new ArgumentException("backup_id is required");
			var b = backups.Get(id!) ?? throw new InvalidOperationException("Backup not found: " + id);
			return new { backup = b, original_il = b.OriginalIl };
		}

		async Task<object> RestoreBackupAsync(string? id, bool confirm) {
			if (string.IsNullOrEmpty(id))
				throw new ArgumentException("backup_id is required");
			var info = backups.Get(id!) ?? throw new InvalidOperationException("Backup not found: " + id);
			if (confirm) {
				bool approved = (bool)await RunOnUiAsync(() => Task.FromResult<object>(AskApproval(
					"restore_backup", info.OriginalPath, "restore", info.Id,
					$"Restore backup {info.Id}\nOriginal: {info.OriginalPath}\nReason: {info.Reason}")));
				if (!approved)
					return new { success = false, canceled = true };
			}
			var restored = backups.Restore(id!);
			bool reloaded;
			try {
				var r = await ReloadAssemblyAsync(restored.OriginalPath);
				reloaded = r.reloaded;
			}
			catch {
				reloaded = false;
				await RunOnUiAsync(() => {
					foreach (var mod in Modules()) {
						if (string.Equals(mod.Document.Filename, restored.OriginalPath, StringComparison.OrdinalIgnoreCase)) {
							appService.DocumentTabService.RefreshModifiedDocument(mod.Document);
							mod.TreeNode.RefreshUI();
						}
					}
					return Task.FromResult<object>(true);
				});
			}
			return new { success = true, backup_id = restored.Id, original_path = restored.OriginalPath, reloaded, message = "File restored" + (reloaded ? " and dnSpy document reloaded from disk." : "; call reload_assembly if needed.") };
		}

		async Task<object> ReloadAssemblyDispatchAsync(string? assembly) {
			var (ok, rel, fn, msg) = await ReloadAssemblyAsync(assembly);
			return new { success = ok, reloaded = rel, filename = fn, message = msg };
		}

		async Task<(bool success, bool reloaded, string filename, string message)> ReloadAssemblyAsync(string? assembly) {
			string path = "";
			bool hadNode = false;
			await RunOnUiAsync(() => {
				var mod = FindModule(assembly);
				path = mod.Document.Filename ?? "";
				DsDocumentNode? topDoc = null;
				for (var n = mod.TreeNode; n is not null; n = n.Parent) {
					if (n.Data is DsDocumentNode ds)
						topDoc = ds;
				}
				if (topDoc is not null) {
					hadNode = true;
					mmapDisabler.Value.Disable(new[] { path });
					appService.DocumentTreeView.Remove(new[] { topDoc });
				}
				return Task.FromResult<object>(true);
			});

			// DocumentService marshals CollectionChanged notifications onto the WPF dispatcher.
			// Yield to a lower-priority dispatcher callback so Remove completes before Add.
			if (hadNode) {
				var dispatcher = Application.Current?.Dispatcher;
				if (dispatcher is not null) {
					var flushed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
					_ = dispatcher.BeginInvoke(new Action(() => flushed.TrySetResult(true)), DispatcherPriority.Background);
					await flushed.Task;
				}
			}

			return await RunOnUiAsync(() => {
				if (!File.Exists(path))
					return Task.FromResult<(bool, bool, string, string)>((false, false, path, "File no longer exists"));
				var doc = appService.DocumentTreeView.DocumentService.TryGetOrCreate(DsDocumentInfo.CreateDocument(path), isAutoLoaded: false);
				events.Log("info", "dnspy", $"Reloaded {path}");
				return Task.FromResult<(bool, bool, string, string)>((doc is not null, doc is not null, path, ""));
			});
		}

		#endregion
	}

	/// <summary>OpenAI-compatible function tool schemas exposed to the agent LLM.</summary>
	static class AgentToolSchemas {
		public static object[] GetAll() => new object[] {
			S("get_status", "Get status and the 'likelyTargets' dll name list; use one of those as the assembly argument in later calls."),
			S("list_assemblies", "List loaded assemblies with isLikelyTarget / referencedBy so the agent can pick an explicit target dll."),
			A("open_assembly", "Load an assembly file into dnSpy's document tree.", new[] { "path" }, new[] { "string" }, "Absolute path to .dll/.exe"),
			S("get_active_context", "Get currently selected node/assembly in dnSpy."),
			A("search_types", "Search TYPE full names (metadata) in user-opened assemblies by default.", new[] { "assembly", "query", "limit" }, new[] { "string", "string", "integer" }, "Omit assembly to search user-opened targets only; '*' includes auto-loaded dependencies"),
			A("search_strings", "Search ldstr string literals inside IL method bodies only (NOT type/method/field names).", new[] { "assembly", "query", "limit" }, new[] { "string", "string", "integer" }, "Omit assembly for user-opened targets only; '*' includes dependencies"),
			A("search_members", "Search field/property/method NAMES (metadata) when search_strings finds nothing.", new[] { "assembly", "query", "limit" }, new[] { "string", "string", "integer" }, "Omit assembly for user-opened targets only; '*' includes dependencies"),
			A("find_references", "Find USAGE SITES of a method/field by scanning IL operands; answers 'who calls this' / 'where is the entry point'.", new[] { "assembly", "type", "member", "limit" }, new[] { "string", "string", "string", "integer" }, "member = method or field name; type optionally filters the member's declaring type"),
			A("decompile_type", "Decompile a whole type to editable C# via dnSpy's ILSpy decompiler.", new[] { "assembly", "type", "include_hidden" }, new[] { "string", "string", "boolean" }, "Assembly name, full/short type name"),
			A("decompile_method", "Decompile a single method to the exact editable C# snippet expected by dnSpy's C# compiler.", new[] { "assembly", "type", "method", "token" }, new[] { "string", "string", "string", "string" }, "Assembly, declaring type, method name or MD token (e.g. 0x06000001)"),
			A("get_method_il", "Dump raw IL instructions of a method (fallback analysis only).", new[] { "assembly", "type", "method", "token" }, new[] { "string", "string", "string", "string" }, "Assembly, type, method or token"),
			A("edit_method_csharp", "PRIMARY EDIT TOOL: replace a method's code with modified C# and let dnSpy compile it back to IL and save. A timestamped backup is always created first.",
				new[] { "assembly", "type", "method", "token", "code", "save", "reason" },
				new[] { "string", "string", "string", "string", "string", "boolean", "string" },
				"code = FULL C# text returned by decompile_method with your modifications applied. Returns diagnostics on compile failure and backup_id."),
			A("edit_class_csharp", "Replace/extend a whole class with modified C# and compile back via dnSpy Roslyn. Creates timestamped backup.",
				new[] { "assembly", "type", "code", "save", "reason" },
				new[] { "string", "string", "string", "boolean", "string" },
				"code = FULL C# text returned by decompile_type with your modifications applied."),
			A("patch_il", "FALLBACK ONLY: patch IL instructions directly when C# compilation fails. Creates timestamped backup; stack balance is not guaranteed.",
				new[] { "assembly", "type", "method", "token", "operations", "save", "reason" },
				new[] { "string", "string", "string", "string", "array", "boolean", "string" },
				"operations: [{op:'replace'|'insert'|'insert_after'|'remove'|'set_operand'|'replace_all', index:N, opcode:'ldc.i4.s', operand:...}]"),
			A("list_backups", "List timestamped backups available for rollback.", new[] { "limit" }, new[] { "integer" }, ""),
			A("get_backup", "Inspect a backup's metadata and original IL snapshot.", new[] { "backup_id" }, new[] { "string" }, ""),
			A("restore_backup", "Roll back an assembly to a timestamped backup.", new[] { "backup_id", "confirm" }, new[] { "string", "boolean" }, ""),
			A("reload_assembly", "Reload an assembly from disk into dnSpy.", new[] { "assembly" }, new[] { "string" }, ""),
		};

		static object S(string name, string desc) => new {
			type = "function",
			function = new { name, description = desc, parameters = new { type = "object", properties = new { }, required = Array.Empty<string>() } },
		};

		static object A(string name, string desc, string[] names, string[] types, string hint) {
			var props = new Dictionary<string, object>();
			for (int i = 0; i < names.Length; i++) {
				object p = types[i] == "integer" ? (object)new { type = "integer", description = "" }
					: types[i] == "boolean" ? new { type = "boolean", description = "" }
					: types[i] == "array" ? new { type = "array", description = "IL operations array", items = new { type = "object" } }
					: new { type = "string", description = i == names.Length - 1 ? hint : "" };
				props[names[i]] = p;
			}
			var req = name switch {
				"open_assembly" => new[] { "path" },
				"search_types" or "search_strings" or "search_members" => new[] { "query" },
				"find_references" => new[] { "member" },
				"decompile_type" => new[] { "type" },
				"edit_class_csharp" => new[] { "type", "code" },
				"decompile_method" or "get_method_il" => new[] { "type", "method" },
				"edit_method_csharp" => new[] { "type", "method", "code" },
				"patch_il" => new[] { "type", "method", "operations" },
				"restore_backup" or "get_backup" => new[] { "backup_id" },
				_ => Array.Empty<string>(),
			};
			return new { type = "function", function = new { name, description = desc, parameters = new { type = "object", properties = props, required = req } } };
		}
	}
}
