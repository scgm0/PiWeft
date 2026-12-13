namespace PiWeft.JavaScript;

/// 在脚本之前求值的 JavaScript。它把宿主桥接函数 <c>__cmCall</c>/<c>__cmOutput</c> 藏在闭包里，
/// 在它们之上搭出 <c>tools</c>、<c>ALL_TOOLS</c>、<c>searchTools</c>/<c>describeTool</c>、
/// <c>text</c>/<c>image</c>/<c>exit</c>/<c>console</c>、<c>store</c>/<c>load</c> 与 <c>models.*</c>。
/// 求值前先冻结内置对象与 globalThis（pi 的 prelude lockdown）：脚本改掉
/// <c>Array.prototype.toJSON</c> 之类会篡改 prelude 向宿主汇报的序列化。
internal static class CodeModePrelude
{
	public const int MaxStoreValueChars = 256 * 1024;

	public const int MaxStoreTotalChars = 1024 * 1024;

	/// 生图第三参数允许的键。脚本侧 <c>imagesOptions</c> 与宿主 <c>ParseImagesOptions</c> 都读这一份，
	/// 任何一边另写列表都会让参数卡在其中一层（宿主支持、脚本却报 unknown option）。
	public static readonly string[] ImageOptionKeys = ["aspectRatio", "size", "background", "outputFormat"];

	/// 求值结果为 <c>{ run }</c>：接受一个 async 函数，返回
	/// <c>{"ok":true,"valueJson":...,"writesJson":"[[key, json], ...]"}</c>
	/// 或 <c>{"ok":false,"errorJson":"{name,message,stack}"}</c>。
	public const string Source =
		"""
		(function (toolsJson, storeJson, pendingJson) {
			"use strict";

			// 宿主桥只留在 prelude 的闭包里：脚本拿不到它们，也就无法伪造输出或提前收尾。
			const hostOutput = __cmOutput;
			const hostCall = __cmCall;
			const hostSearch = __cmSearch;
			const hostApi = __cmApi;
			const hostDescribe = __cmDescribe;
			const hostDescribeNamespace = __cmDescribeNamespace;
			const hostModels = __cmModels;
			const hostModelCall = __cmModelCall;
			const finish = __cmFinish;
			[
				"__cmOutput", "__cmCall", "__cmSearch", "__cmApi", "__cmDescribe", "__cmDescribeNamespace", "__cmModels", "__cmModelCall", "__cmFinish",
			].forEach(function (name) {
				try { delete globalThis[name]; } catch (error) { }
			});

			// 冻结从内置对象可达的整张图。只冻结不够：原型上的只读数据属性会让
			// `this.name = "MyError"` 这类常见写法抛错，所以常被覆盖的属性改成
			// setter，把值定义到实例上。
			(function lockdown() {
				const OVERRIDABLE = new Set(["constructor", "name", "message", "toString", "toLocaleString", "valueOf", "toJSON"]);
				const seen = new Set([globalThis]);
				const queue = [];
				const add = function (value) {
					if (((typeof value === "object" && value !== null) || typeof value === "function") && !seen.has(value)) {
						seen.add(value);
						queue.push(value);
					}
				};

				function allowOverride(object, key, value, enumerable) {
					const descriptor = Object.getOwnPropertyDescriptor({
						get accessor() { return value; },
						set accessor(next) {
							if (this === object) {
								throw new TypeError("Cannot assign to read only property '" + String(key) + "' of a built-in");
							}
							if ((typeof this !== "object" || this === null) && typeof this !== "function") return;
							Object.defineProperty(this, key, { value: next, writable: true, enumerable: true, configurable: true });
						}
					}, "accessor");
					Object.defineProperty(object, key, {
						get: descriptor.get,
						set: descriptor.set,
						enumerable: enumerable,
						configurable: false
					});
					add(descriptor.get);
					add(descriptor.set);
				}

				const keys = Reflect.ownKeys(globalThis);
				for (let index = 0; index < keys.length; index++) {
					const descriptor = Object.getOwnPropertyDescriptor(globalThis, keys[index]);
					add(descriptor.value);
					add(descriptor.get);
					add(descriptor.set);
					if ("value" in descriptor && descriptor.configurable) {
						Object.defineProperty(globalThis, keys[index], { writable: false, configurable: false });
					}
				}

				add(Object.getPrototypeOf(Int8Array));
				add(Object.getPrototypeOf([][Symbol.iterator]()));
				add(Object.getPrototypeOf(new Map()[Symbol.iterator]()));
				add(Object.getPrototypeOf(new Set()[Symbol.iterator]()));
				add(Object.getPrototypeOf(""[Symbol.iterator]()));
				add(Object.getPrototypeOf(/a/[Symbol.matchAll]("")));

				while (queue.length > 0) {
					const object = queue.pop();
					add(Object.getPrototypeOf(object));
					const descriptors = Object.getOwnPropertyDescriptors(object);
					const ownKeys = Reflect.ownKeys(descriptors);
					for (let index = 0; index < ownKeys.length; index++) {
						const key = ownKeys[index];
						const descriptor = descriptors[key];
						if ("value" in descriptor) {
							add(descriptor.value);
							if (descriptor.writable && descriptor.configurable &&
								(object === Object.prototype || OVERRIDABLE.has(key))) {
								allowOverride(object, key, descriptor.value, descriptor.enumerable);
							}
						} else {
							add(descriptor.get);
							add(descriptor.set);
						}
					}
					Object.freeze(object);
				}
			})();

			const stringify = JSON.stringify;
			const parse = JSON.parse;
			const ErrorCtor = Error;
			const TypeErrorCtor = TypeError;
			const RangeErrorCtor = RangeError;
			const MAX_STORE_VALUE_CHARS = __MAX_STORE_VALUE_CHARS__;
			const MAX_STORE_TOTAL_CHARS = __MAX_STORE_TOTAL_CHARS__;
			const EXIT = Object.freeze({});
			let finished = false;

			function errorText(error) {
				const head = error && error.message ? (error.name || "Error") + ": " + error.message : String(error);
				const frames = error && typeof error.stack === "string"
					? error.stack.split("\n").filter(function (line) { return line.trim() && line.indexOf("codemode-prelude.js") === -1; })
					: [];
				return [head].concat(frames).join("\n");
			}

			function format(value) {
				if (typeof value === "string") return value;
				if (value instanceof ErrorCtor) return errorText(value);
				try {
					const json = stringify(value);
					return json === undefined ? String(value) : json;
				} catch (error) {
					return String(value);
				}
			}

			function describeError(error) {
				try {
					if (error instanceof ErrorCtor) {
						return stringify({ name: String(error.name), message: String(error.message), stack: errorText(error) });
					}
					return stringify({ message: String(format(error)) });
				} catch (inner) {
					return stringify({ message: "The script threw a value that cannot be described" });
				}
			}

			// 宿主以 JSON 文本解析调用结果，拒绝值统一变成带 message 的 Error。
			function caller(name) {
				return function () {
					let json;
					try {
						json = arguments.length === 0 ? "null" : stringify(arguments[0]);
					} catch (error) {
						return Promise.reject(error);
					}
					return hostCall(name, json === undefined ? "null" : json).then(
						function (payload) {
							return payload === null || payload === undefined ? undefined : parse(payload);
						},
						function (error) {
							throw new ErrorCtor(typeof error === "string" ? error : format(error));
						});
				};
			}

			const tools = Object.create(null);
			const allTools = [];
			const listed = parse(toolsJson);
			// 仍在连接的命名空间：它们的工具还没到，按名字调用时由宿主等待。
			const pendingNamespaces = parse(pendingJson);
			for (let index = 0; index < listed.length; index++) {
				const entry = listed[index];
				const fn = caller(entry.name);
				// 两个工具名规范化到同一个标识符时，先出现的那个生效。
				if (!(entry.jsName in tools)) {
					tools[entry.jsName] = fn;
					allTools.push(Object.freeze({ name: entry.jsName, description: entry.description }));
				}
				if (!(entry.name in tools)) tools[entry.name] = fn;
			}
			Object.freeze(tools);
			Object.freeze(allTools);

			// api(...)：命名空间、工具名、{ query, namespace?, limit? } 或 { namespace }。
			// 宿主会先等被点名的 pending 命名空间，再按同一份目录回答。
			function api() {
				const args = [];
				for (let index = 0; index < arguments.length; index++) args.push(arguments[index]);
				let json;
				try {
					json = stringify(args);
				} catch (error) {
					return Promise.reject(error);
				}
				if (json === undefined) return Promise.reject(new TypeErrorCtor("api() arguments are not JSON-serializable"));
				try {
					return hostApi(json);
				} catch (error) {
					return Promise.reject(error);
				}
			}

			// 未列在描述里的工具（被预算裁掉或 MCP 提供的）用这些函数按需发现。
			// pi 的发现函数是 async；用 Promise.resolve 保持脚本里的 await 形状一致。
			function searchTools(query, options) {
				try {
					if (typeof query !== "string") throw new TypeErrorCtor("searchTools() expects a query string");
					const settings = options === undefined || options === null ? {} : options;
					const limit = settings.limit === undefined ? 8 : settings.limit;
					if (typeof limit !== "number" || !Number.isInteger(limit) || limit <= 0) {
						throw new TypeErrorCtor("searchTools() limit must be a positive integer");
					}
					const namespace = settings.namespace;
					if (namespace !== undefined && namespace !== null && typeof namespace !== "string") {
						throw new TypeErrorCtor("searchTools() namespace must be a string");
					}
					return Promise.resolve(hostSearch(query, limit, namespace === undefined ? null : namespace)).then(parse);
				} catch (error) {
					return Promise.reject(error);
				}
			}

			function describeTool(name) {
				try {
					if (typeof name !== "string") throw new TypeErrorCtor("describeTool() expects a tool name");
					return Promise.resolve(hostDescribe(name)).then(function (description) {
						return description === undefined || description === null ? undefined : String(description);
					});
				} catch (error) {
					return Promise.reject(error);
				}
			}

			function describeNamespace(name) {
				try {
					if (typeof name !== "string") throw new TypeErrorCtor("describeNamespace() expects a namespace name");
					return Promise.resolve(hostDescribeNamespace(name)).then(function (raw) {
						return raw === undefined || raw === null ? undefined : parse(raw);
					});
				} catch (error) {
					return Promise.reject(error);
				}
			}

			// models.*：目录查询，与 pi 的 getModelsOfType/getAvailableOfType/getModelOfType 一致。
			const MODEL_TYPES = ["chat", "image", "classifier"];

			function modelTypeOf(value) {
				if (typeof value === "string" && MODEL_TYPES.indexOf(value) !== -1) return value;
				throw new TypeErrorCtor("Unknown model type " + stringify(value) + '. Use "chat", "image", or "classifier".');
			}

			function modelProviderOf(value) {
				if (value === undefined || value === null) return undefined;
				if (typeof value !== "string") throw new TypeErrorCtor("provider must be a string");
				return value;
			}

			function modelQuery(operation, type, provider, id) {
				const raw = hostModels(
					operation,
					type,
					provider === undefined ? null : provider,
					id === undefined ? null : id);
				return raw === undefined ? undefined : parse(raw);
			}

			// 分类与生图：模型对象来自上面的目录查询，context 形状由宿主校验。
			function modelCall(operation, model, context, options) {
				const label = "models." + operation;
				if (model === undefined || model === null || typeof model !== "object" || Array.isArray(model) ||
					typeof model.provider !== "string" || typeof model.id !== "string") {
					throw new TypeErrorCtor(label + "() expects a model object from models.getModelOfType() or models.getModelsOfType()");
				}
				let json;
				try {
					json = stringify(context === undefined ? null : context);
				} catch (error) {
					throw new TypeErrorCtor(label + "() context is not JSON-serializable: " + format(error));
				}
				let optionsJson;
				if (options !== undefined && options !== null) {
					const checked = imagesOptions(label, options);
					try {
						optionsJson = stringify(checked);
					} catch (error) {
						throw new TypeErrorCtor(label + "() options are not JSON-serializable: " + format(error));
					}
				}
				return hostModelCall(
					operation,
					model.provider,
					model.id,
					json === undefined ? "null" : json,
					optionsJson === undefined ? null : optionsJson).then(parse);
			}

			// 生图第三参数的白名单、文案里的形状都从 __IMAGE_OPTION_KEYS__ 生成，与宿主读同一份常量。
			// 不认识的键当场报错，不悄悄忽略。
			const IMAGE_OPTION_KEYS = __IMAGE_OPTION_KEYS__;
			const IMAGE_OPTION_SHAPE = "{ " + IMAGE_OPTION_KEYS.map(function (name) { return name + "?"; }).join(", ") + " }";

			function imagesOptions(label, options) {
				if (typeof options !== "object" || Array.isArray(options)) {
					throw new TypeErrorCtor(label + "() expects an options object as its third argument: " + IMAGE_OPTION_SHAPE);
				}
				const checked = {};
				for (const key of Object.keys(options)) {
					if (IMAGE_OPTION_KEYS.indexOf(key) === -1) {
						throw new TypeErrorCtor(label + "() does not accept options." + key + ". Expected options: " + IMAGE_OPTION_SHAPE);
					}
					const value = options[key];
					if (typeof value !== "string" || value.trim().length === 0) {
						throw new TypeErrorCtor(label + "() options." + key + " must be a non-empty string");
					}
					checked[key] = value.trim();
				}
				return checked;
			}

			const models = Object.freeze({
				getModelsOfType: function (type, provider) {
					return modelQuery("list", modelTypeOf(type), modelProviderOf(provider), undefined);
				},
				getAvailableOfType: function (type, provider) {
					return modelQuery("available", modelTypeOf(type), modelProviderOf(provider), undefined);
				},
				getModelOfType: function (type, provider, id) {
					const resolved = modelTypeOf(type);
					if (typeof provider !== "string" || typeof id !== "string") {
						throw new TypeErrorCtor('models.getModelOfType(type, provider, id) expects three strings, for example ("chat", "anthropic", "claude-sonnet-4-5")');
					}
					return modelQuery("get", resolved, provider, id);
				},
				classify: function (model, context) {
					return modelCall("classify", model, context);
				},
				generateImages: function (model, context, options) {
					return modelCall("generateImages", model, context, options);
				},
			});

			// 读取不存在的成员时直接报错并提示相近的名字，不留到后面变成 "not a function"。
			function comparable(name) {
				return name.toLowerCase().replace(/[^a-z0-9]/g, "");
			}

			// 名字按小写、去标点比较：成员只差大小写/标点时解析到那一个成员（pi 的 findToolNamed 口径）。
			// 命名空间按 __ 分段比较，所以 tools.MCP.Docs.Search、tools.mcp.docs.search、
			// tools.mcp__docs__search 都是同一个工具；别名（服务器原名）同样可用。
			const pendingEntries = pendingNamespaces || [];
			// 命名空间表按需构建：不用 tools.<ns>.<tool> 的脚本（多数）不必为整份目录建索引。
			let accessTools = null;
			let accessNamespaces = null;
			let accessToolByKey = null;
			let accessNamespaceByKey = null;

			function segmentsOf(name) {
				return String(name).split("__").filter(function (part) { return part.length > 0; });
			}

			function keyOf(segments) {
				return segments.map(comparable);
			}

			function keyText(key) {
				return key.join("\u0001");
			}

			function samePath(left, right) {
				if (left.length !== right.length) return false;
				for (var index = 0; index < left.length; index++) if (left[index] !== right[index]) return false;
				return true;
			}

			function startsWithPath(path, prefix) {
				if (prefix.length > path.length) return false;
				for (var index = 0; index < prefix.length; index++) if (path[index] !== prefix[index]) return false;
				return true;
			}

			function addAccessTool(segments, name) {
				var key = keyOf(segments);
				var text = keyText(key);
				if (accessToolByKey.has(text)) return;
				accessToolByKey.set(text, name);
				accessTools.push({ key: key, name: name });
			}

			function addAccessNamespace(segments, name, pending) {
				var key = keyOf(segments);
				var text = keyText(key);
				var existing = accessNamespaceByKey.get(text);
				if (existing !== undefined) {
					existing.pending = existing.pending || pending;
					return;
				}
				var entry = { key: key, name: name, pending: pending };
				accessNamespaceByKey.set(text, entry);
				accessNamespaces.push(entry);
			}

			function ensureAccess() {
				if (accessTools !== null) return;
				accessTools = [];
				accessNamespaces = [];
				accessToolByKey = new Map();
				accessNamespaceByKey = new Map();

				for (var listedIndex = 0; listedIndex < listed.length; listedIndex++) {
					var listedTool = listed[listedIndex];
					if (!listedTool.namespace) continue;
					var toolSegments = segmentsOf(listedTool.name);
					var canonicalSegments = segmentsOf(listedTool.namespace);
					// 工具名是扁平的全名（mcp__docs__search）：命名空间之后的尾部按 canonical 前缀算，
					// 别名只替换前缀，不能拿别名去切工具名。
					var prefixSegments = toolSegments.slice(0, canonicalSegments.length);
					var rest = samePath(keyOf(prefixSegments), keyOf(canonicalSegments))
						? toolSegments.slice(canonicalSegments.length)
						: toolSegments;
					var spaces = [listedTool.namespace].concat(Array.isArray(listedTool.aliases) ? listedTool.aliases : []);
					for (var spaceIndex = 0; spaceIndex < spaces.length; spaceIndex++) {
						var spaceSegments = segmentsOf(spaces[spaceIndex]);
						addAccessTool(spaceSegments.concat(rest), listedTool.name);
						addAccessNamespace(spaceSegments, spaces[spaceIndex], false);
					}
				}

				for (var pendingIndex = 0; pendingIndex < pendingEntries.length; pendingIndex++) {
					var pendingEntry = pendingEntries[pendingIndex];
					var pendingSpaces = [pendingEntry.name].concat(pendingEntry.aliases || []);
					for (var pendingSpaceIndex = 0; pendingSpaceIndex < pendingSpaces.length; pendingSpaceIndex++) {
						addAccessNamespace(segmentsOf(pendingSpaces[pendingSpaceIndex]), pendingEntry.name, true);
					}
				}
			}

			function findAccess(segments) {
				ensureAccess();
				var key = keyOf(segments);
				var text = keyText(key);
				var toolName = accessToolByKey.get(text);
				if (toolName !== undefined) return { tool: toolName };
				var namespace = accessNamespaceByKey.get(text);
				if (namespace !== undefined) return { namespace: namespace };
				if (key.length === 0) return null;
				for (var prefixToolIndex = 0; prefixToolIndex < accessTools.length; prefixToolIndex++) {
					if (startsWithPath(accessTools[prefixToolIndex].key, key)) return { prefix: true };
				}
				for (var prefixNamespaceIndex = 0; prefixNamespaceIndex < accessNamespaces.length; prefixNamespaceIndex++) {
					if (startsWithPath(accessNamespaces[prefixNamespaceIndex].key, key)) return { prefix: true };
				}
				return null;
			}

			function hasToolsUnder(namespace) {
				for (var index = 0; index < accessTools.length; index++) {
					if (startsWithPath(accessTools[index].key, namespace.key)) return true;
				}
				return false;
			}

			function pendingCall(namespaceName, property) {
				return caller(namespaceName + "__" + property);
			}

			function namespaceProxy(segments) {
				return new Proxy({}, {
					get: function (target, property) {
						if (typeof property !== "string" || property in Object.prototype ||
							property === "then" || property === "toJSON") {
							return Reflect.get(target, property);
						}

						var next = segments.concat(segmentsOf(property));
						var hit = findAccess(next);
						if (hit && hit.tool) return caller(hit.tool);
						if (hit && hit.prefix) return namespaceProxy(next);
						if (hit && hit.namespace) return namespaceProxy(next);

						var self = findAccess(segments);
						if (self && self.namespace && self.namespace.pending && !hasToolsUnder(self.namespace)) {
							return pendingCall(self.namespace.name, property);
						}

						throw new TypeErrorCtor(
							"tools." + next.join(".") + " does not exist, and no tool or namespace matches it. " +
							"ALL_TOOLS lists every tool; await api(\"<namespace>\") shows a namespace's tools.");
					},
				});
			}

			function namespaceOf(property) {
				var segments = segmentsOf(property);
				var hit = findAccess(segments);
				if (hit === null) {
					// tools.mcp__docs__search（整个工具名当一个属性）：pending 命名空间的前缀匹配后
					// 直接交给宿主等待，和 tools.mcp__docs.search 走同一条 pending 路径。
					var key = keyOf(segments);
					for (var index = 0; index < accessNamespaces.length; index++) {
						var namespace = accessNamespaces[index];
						if (namespace.pending && key.length > namespace.key.length && startsWithPath(key, namespace.key)) {
							return caller(property);
						}
					}

					return null;
				}

				if (hit.tool) return caller(hit.tool);
				return namespaceProxy(segments);
			}

			function guard(target, label, names) {
				return new Proxy(target, {
					get: function (object, property, receiver) {
						if (typeof property !== "string" || property in object || property in Object.prototype ||
							property === "then" || property === "toJSON") {
							return Reflect.get(object, property, receiver);
						}
						const wanted = comparable(property);
						const exact = names.filter(function (name) { return comparable(name) === wanted; });
						if (exact.length === 1) return object[exact[0]];
						const namespace = namespaceOf(property);
						if (namespace !== null) return namespace;
						const close = exact.length > 0
							? exact
							: names.filter(function (name) {
								const other = comparable(name);
								return wanted && (other.indexOf(wanted) !== -1 || wanted.indexOf(other) !== -1);
							});
						let message = label + "." + property + " does not exist.";
						if (close.length > 0) message += " Did you mean " + close.slice(0, 5).map(function (name) { return label + "." + name; }).join(", ") + "?";
						else if (names.length <= 20) message += " Available: " + names.join(", ") + ".";
						message += " ALL_TOOLS lists every tool; await api(\"" + property + "\") searches them.";
						throw new TypeErrorCtor(message);
					},
				});
			}

			const toolsProxy = guard(tools, "tools", allTools.map(function (tool) { return tool.name; }));

			// key -> JSON 文本。大小按 key 与 JSON 的字符数计。
			const stored = new Map(Object.entries(parse(storeJson)));
			const writes = new Map();
			let storedChars = 0;
			stored.forEach(function (json, key) { storedChars += key.length + json.length; });

			const STORE_HINT = "store() is for small state such as IDs or summaries. Keep large data in variables, or write it to a file with a tool.";

			function checkKey(name, key) {
				if (typeof key !== "string") throw new TypeErrorCtor(name + "() key must be a string");
			}

			function store(key, value) {
				checkKey("store", key);
				const previous = stored.has(key) ? key.length + stored.get(key).length : 0;
				if (value === undefined) {
					stored.delete(key);
					storedChars -= previous;
					writes.set(key, undefined);
					return;
				}
				let json;
				try {
					json = stringify(value);
				} catch (error) {
					throw new TypeErrorCtor("store(" + stringify(key) + ") value is not JSON-serializable: " + format(error));
				}
				if (json === undefined) {
					throw new TypeErrorCtor("store(" + stringify(key) + ") value is not JSON-serializable");
				}
				if (json.length > MAX_STORE_VALUE_CHARS) {
					throw new RangeErrorCtor("store(" + stringify(key) + ") value has " + json.length +
						" characters of JSON, more than the limit of " + MAX_STORE_VALUE_CHARS + ". " + STORE_HINT);
				}
				const next = storedChars - previous + key.length + json.length;
				if (next > MAX_STORE_TOTAL_CHARS) {
					throw new RangeErrorCtor("store is full: stored values would exceed " + MAX_STORE_TOTAL_CHARS +
						" characters of JSON. Delete keys with store(key, undefined). " + STORE_HINT);
				}
				stored.set(key, json);
				storedChars = next;
				writes.set(key, json);
			}

			function load(key) {
				checkKey("load", key);
				const json = stored.get(key);
				return json === undefined ? undefined : parse(json);
			}

			function serializeWrites() {
				const entries = [];
				writes.forEach(function (json, key) {
					entries.push(json === undefined ? [key] : [key, json]);
				});
				return stringify(entries);
			}

			function output(kind, data, mimeType) {
				if (finished) return;
				hostOutput(kind, data, mimeType === undefined ? null : mimeType);
			}

			// 原始值取字符串形式，其余转成 JSON。
			function outputText(value) {
				if (value === undefined || value === null || (typeof value !== "object" && typeof value !== "function")) {
					return String(value);
				}
				const json = stringify(value);
				return json === undefined ? String(value) : json;
			}

			function text(value) {
				let rendered;
				try {
					rendered = outputText(value);
				} catch (error) {
					throw new TypeErrorCtor(error instanceof ErrorCtor ? error.message : String(error));
				}
				output("text", rendered, null);
			}

			const IMAGE_HELPER_EXPECTS = 'image expects a non-empty image URL string, an object with image_url, or an image block { type: "image", data, mimeType }';

			function imageUrl(value) {
				if (typeof value === "string") return value;
				if (typeof value !== "object" || value === null || Array.isArray(value)) {
					throw new TypeErrorCtor(IMAGE_HELPER_EXPECTS);
				}
				if (value.image_url !== undefined) {
					if (typeof value.image_url !== "string") throw new TypeErrorCtor(IMAGE_HELPER_EXPECTS);
					return value.image_url;
				}
				if (typeof value.type !== "string") throw new TypeErrorCtor(IMAGE_HELPER_EXPECTS);
				if (value.type !== "image") throw new TypeErrorCtor('image only accepts image blocks, got "' + value.type + '"');
				if (typeof value.data !== "string" || value.data === "") throw new TypeErrorCtor("image expected image block data");
				if (value.data.toLowerCase().indexOf("data:") === 0) return value.data;
				return "data:;base64," + value.data;
			}

			// provider 能内联接受的格式签名（PNG、JPEG、GIF、WebP）；base64 前缀即字节签名。
			const IMAGE_SIGNATURES = [
				["image/png", /^iVBORw0KGg/],
				["image/jpeg", /^[/]9j[/](?!9)/],
				["image/gif", /^R0lGOD[dl]h/],
				["image/webp", /^UklG.{8}RUJQ/],
			];

			function image(value) {
				const url = imageUrl(value);
				if (url === "") throw new TypeErrorCtor(IMAGE_HELPER_EXPECTS);
				const colon = url.indexOf(":");
				const scheme = colon === -1 ? "" : url.slice(0, colon).toLowerCase();
				if (scheme === "http" || scheme === "https") {
					throw new TypeErrorCtor("remote image URLs are not supported in tool outputs. Pass a base64 data URI instead");
				}
				const comma = url.indexOf(",");
				const header = comma === -1 ? [] : url.slice(colon + 1, comma).split(";");
				if (scheme !== "data" || comma === -1 || !header.slice(1).some(function (part) { return part.toLowerCase() === "base64"; })) {
					throw new TypeErrorCtor("invalid image output. Pass a base64 data URI instead");
				}
				const data = url.slice(comma + 1).replace(/\s+/g, "");
				if (data.length % 4 !== 0 || !/^[A-Za-z0-9+/]+={0,2}$/.test(data)) {
					throw new TypeErrorCtor("invalid image output. The image data is not valid base64 (truncated or corrupted?)");
				}
				const head = data.slice(0, 16);
				let signature = null;
				for (let index = 0; index < IMAGE_SIGNATURES.length; index++) {
					if (IMAGE_SIGNATURES[index][1].test(head)) {
						signature = IMAGE_SIGNATURES[index][0];
						break;
					}
				}
				if (signature === null) {
					throw new TypeErrorCtor("invalid image output. The image data is not a PNG, JPEG, GIF, or WebP image");
				}
				output("image", data, signature);
			}

			function exit() {
				finished = true;
				throw EXIT;
			}

			const console = Object.create(null);
			["log", "info", "warn", "error", "debug"].forEach(function (level) {
				console[level] = function () {
					if (finished) return;
					const parts = [];
					for (let index = 0; index < arguments.length; index++) parts.push(format(arguments[index]));
					output("console", parts.join(" "), null);
				};
			});
			Object.freeze(console);

			Object.defineProperty(globalThis, "tools", { value: toolsProxy, enumerable: true });
			Object.defineProperty(globalThis, "ALL_TOOLS", { value: allTools, enumerable: true });
			Object.defineProperty(globalThis, "console", { value: console, enumerable: true });
			Object.defineProperty(globalThis, "text", { value: text, enumerable: true });
			Object.defineProperty(globalThis, "image", { value: image, enumerable: true });
			Object.defineProperty(globalThis, "exit", { value: exit, enumerable: true });
			Object.defineProperty(globalThis, "store", { value: store, enumerable: true });
			Object.defineProperty(globalThis, "load", { value: load, enumerable: true });
			Object.defineProperty(globalThis, "api", { value: api, enumerable: true });
			Object.defineProperty(globalThis, "searchTools", { value: searchTools, enumerable: true });
			Object.defineProperty(globalThis, "describeTool", { value: describeTool, enumerable: true });
			Object.defineProperty(globalThis, "describeNamespace", { value: describeNamespace, enumerable: true });
			Object.defineProperty(globalThis, "models", { value: models, enumerable: true });

			// 不返回 Promise：宿主只启动它，然后在本线程泵任务队列，直到 finish 收到结果。
			async function run(fn) {
				let payload;
				try {
					const value = await fn();
					payload = stringify({
						ok: true,
						valueJson: value === undefined ? null : stringify(value),
						writesJson: serializeWrites(),
					});
				} catch (error) {
					payload = finished
						? stringify({ ok: true, valueJson: null, writesJson: serializeWrites() })
						: stringify({ ok: false, errorJson: describeError(error) });
				}
				finish(payload);
			}

			return { run: run };
		})
		""";
}
