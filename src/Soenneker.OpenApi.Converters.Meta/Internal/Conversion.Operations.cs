using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Soenneker.OpenApi.Converters.Meta.Internal;

internal sealed partial class Conversion
{
    private readonly Dictionary<JsonArray, HashSet<string>> _unionReferences = new();

    private void AddOperation(string nodeName, JsonObject api)
    {
        string method = RequiredString(api, "method", nodeName) switch
        {
            "GET" => "get",
            "POST" => "post",
            "PUT" => "put",
            "DELETE" => "delete",
            "PATCH" => "patch",
            "HEAD" => "head",
            "OPTIONS" => "options",
            string other => other.ToLowerInvariant()
        };
        if (method is not ("get" or "post" or "put" or "patch" or "delete" or "head" or "options"))
            throw new FormatException($"Unsupported HTTP method '{method}' in '{nodeName}'.");
        string endpoint = Text(api, "endpoint") ?? "";
        string? basePath = Text(api, "basePath");
        string path = BuildPath(basePath, endpoint);
        if (path.Contains('?') || path.Contains('#')) throw new FormatException($"Invalid endpoint path '{path}'.");
        var parameters = new JsonArray();
        JsonArray apiParameters = Array(api, "params");
        bool hasOverrides = options.ResponseSchemaOverrides.Count != 0;
        string key = apiParameters.Count == 0 && !hasOverrides
            ? string.Empty
            : $"{nodeName} {method.ToUpperInvariant()} {endpoint}".TrimEnd();
        var seen = new HashSet<string>(apiParameters.Count, StringComparer.Ordinal);
        foreach (ValueMatch match in Regex.EnumerateMatches(path, @"\{([^{}]+)\}"))
        {
            string name = path.Substring(match.Index + 1, match.Length - 2);
            if (seen.Add(name))
                parameters.Add((JsonNode?)new JsonObject { ["name"] = name, ["in"] = "path", ["required"] = true,
                    ["schema"] = new JsonObject { ["type"] = "string" } });
        }

        seen.Clear();
        bool bodyMethod = method is "post" or "put" or "patch";
        JsonObject? bodyProperties = bodyMethod ? new JsonObject() : null;
        JsonArray? required = null;
        bool file = false;
        foreach (JsonNode? paramNode in apiParameters)
        {
            JsonObject param = Object(paramNode, key);
            string name = RequiredString(param, "name", key);
            if (!seen.Add(name)) throw new FormatException($"Duplicate parameter '{name}' in '{key}'.");
            string type = RequiredString(param, "type", key);
            JsonObject schema = Type(type);
            bool isRequired = param["required"]?.GetValue<bool>() ?? false;
            if (bodyProperties != null)
            {
                bodyProperties[name] = schema;
                if (isRequired) (required ??= new JsonArray()).Add((System.Text.Json.Nodes.JsonNode?)name);
                file |= type == "file";
            }
            else
            {
                var parameter = new JsonObject { ["name"] = name, ["in"] = "query", ["required"] = isRequired };
                // Meta accepts complex values as JSON in a single query value, not exploded objects.
                if (IsComplex(schema)) parameter["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = schema } };
                else parameter["schema"] = schema;
                parameters.Add((System.Text.Json.Nodes.JsonNode?)parameter);
            }
        }
        if (method == "get")
        {
            if (!seen.Contains("fields")) AddQuery(parameters, "fields", new JsonObject { ["type"] = "string" });
            if (endpoint.Length > 0 && basePath is null)
            {
                if (!seen.Contains("limit")) AddQuery(parameters, "limit", new JsonObject { ["type"] = "integer", ["minimum"] = 1 });
                if (!seen.Contains("after")) AddQuery(parameters, "after", new JsonObject { ["type"] = "string" });
                if (!seen.Contains("before")) AddQuery(parameters, "before", new JsonObject { ["type"] = "string" });
            }
        }

        string returnType = Text(api, "return") ?? "Object";
        JsonObject response;
        if (hasOverrides && options.ResponseSchemaOverrides.TryGetValue(key, out JsonObject? responseOverride)) response = (JsonObject)responseOverride.DeepClone();
        else if (method == "get")
        {
            response = Type(returnType);
            if (endpoint.Length > 0 && basePath is null)
            {
                response = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject
                {
                    ["data"] = new JsonObject { ["type"] = "array", ["items"] = response },
                    ["paging"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = true },
                    ["summary"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = true }
                } };
                _diagnostics.Add("GET edge responses are inferred as data arrays with optional paging and summary; use ResponseSchemaOverrides for exceptions.");
            }
        }
        else
        {
            response = new JsonObject { ["type"] = "object", ["additionalProperties"] = true, ["x-meta-return-type"] = returnType };
            _diagnostics.Add("Mutation responses are open objects: Meta SDK return types do not define HTTP response payloads. Use ResponseSchemaOverrides for precise responses.");
        }

        var operation = new JsonObject
        {
            ["operationId"] = OperationId(method, path),
            ["tags"] = new JsonArray(nodeName), ["parameters"] = parameters,
            ["x-meta-operations"] = new JsonArray(new JsonObject { ["node"] = nodeName, ["name"] = Text(api, "name"), ["method"] = method, ["endpoint"] = endpoint, ["basePath"] = basePath,
                ["returnType"] = returnType, ["parameters"] = apiParameters.DeepClone() }),
            ["responses"] = new JsonObject
            {
                ["200"] = new JsonObject { ["description"] = "Successful response", ["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = response } } },
                ["default"] = new JsonObject { ["description"] = "Graph API error", ["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = new JsonObject
                { ["type"] = "object", ["properties"] = new JsonObject { ["error"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = true } } } } } }
            }
        };
        if (bodyProperties != null)
        {
            var bodySchema = new JsonObject { ["type"] = "object", ["properties"] = bodyProperties };
            if (required != null) bodySchema["required"] = required;
            var encoding = new JsonObject();
            for (int i = 0; i < bodyProperties.Count; i++)
            {
                (string name, JsonNode? schema) = bodyProperties.GetAt(i);
                if (!IsComplex((JsonObject)schema!)) continue;
                if (file) encoding[name] = new JsonObject { ["contentType"] = "application/json" };
                else
                {
                    // OpenAPI ignores contentType for URL-encoded bodies. Model the actual JSON string on the wire.
                    bodyProperties[name] = null;
                    bodyProperties[name] = new JsonObject { ["type"] = "string", ["description"] = "A JSON-encoded value.",
                        ["contentMediaType"] = "application/json", ["contentSchema"] = schema };
                }
            }
            var media = new JsonObject { ["schema"] = bodySchema };
            if (encoding.Count > 0) media["encoding"] = encoding;
            operation["requestBody"] = new JsonObject { ["required"] = required != null, ["content"] = new JsonObject
                { [file ? "multipart/form-data" : "application/x-www-form-urlencoded"] = media } };
        }

        if (_paths[path] is not JsonObject pathItem) _paths[path] = pathItem = new JsonObject();
        if (pathItem[method] is JsonObject existing)
        {
            MergeOperation(existing, operation);
            _diagnostics.Add($"Merged node-specific operations for {method.ToUpperInvariant()} {path}; requirements may vary by node type.");
        }
        else pathItem[method] = operation;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static string BuildPath(string? basePath, string endpoint)
    {
        if (basePath == null)
        {
            if (endpoint.Length == 0)
                return "/{id}";
            if (endpoint[0] != '/' && endpoint[^1] != '/')
                return "/{id}/" + endpoint;
            return string.Concat("/{id}/", endpoint.AsSpan().Trim('/'));
        }

        ReadOnlySpan<char> root = basePath.AsSpan().Trim('/');
        return endpoint.Length == 0 ? string.Concat("/", root) : string.Concat("/", root, "/", endpoint.AsSpan().Trim('/'));
    }

    private string OperationId(string method, string path)
    {
        string name = OperationName(method, path);
        // The validated method already prefixes every key. Only the original path can distinguish collisions.
        ref string? existing = ref CollectionsMarshal.GetValueRefOrAddDefault(_operationIds, name, out bool found);
        if (!found)
            existing = path;
        else if (existing != path)
        {
            string identity = method + " " + path;
            name += "_" + System.Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            _operationIds[name] = path;
        }
        return name;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static string OperationName(string method, string path)
    {
        int length = 0;
        bool separator = false;
        foreach (char c in path)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                length += separator ? 2 : 1;
                separator = false;
            }
            else
                separator = length != 0;
        }

        return string.Create(method.Length + 1 + length, (method, path), [MethodImpl(MethodImplOptions.AggressiveOptimization)] static (target, state) =>
        {
            state.method.CopyTo(target);
            int index = state.method.Length;
            target[index++] = '_';
            bool pending = false;
            foreach (char c in state.path)
            {
                if (!char.IsAsciiLetterOrDigit(c))
                {
                    pending = index > state.method.Length + 1;
                    continue;
                }

                if (pending)
                    target[index++] = '_';
                target[index++] = c;
                pending = false;
            }
        });
    }

    private void MergeOperation(JsonObject target, JsonObject source)
    {
        // Run visits each node once. Contributions from the same node are contiguous for this operation.
        JsonArray tags = target["tags"]!.AsArray();
        JsonArray definitions = target["x-meta-operations"]!.AsArray();
        JsonArray incoming = source["x-meta-operations"]!.AsArray();
        JsonObject definition = incoming[0]!.AsObject();
        string? node = Text(definition, "node");
        bool duplicate = false;
        if (tags[^1]!.GetValue<string>() != node)
            tags.Add((JsonNode?)node);
        else
        {
            for (int i = definitions.Count - 1; i >= 0; i--)
            {
                JsonObject prior = definitions[i]!.AsObject();
                if (Text(prior, "node") != node) break;
                if (JsonNode.DeepEquals(prior, definition))
                {
                    duplicate = true;
                    break;
                }
            }
        }
        if (!duplicate)
        {
            incoming.RemoveAt(0);
            definitions.Add((JsonNode)definition);
        }

        var targetParams = (JsonArray)target["parameters"]!;
        var sourceParams = (JsonArray)source["parameters"]!;
        var targetIndex = new Dictionary<(string?, string?), JsonObject>(targetParams.Count);
        var incomingQueries = new HashSet<string?>(sourceParams.Count, StringComparer.Ordinal);
        foreach (JsonNode? item in sourceParams)
        {
            JsonObject parameter = item!.AsObject();
            if (Text(parameter, "in") == "query")
                incomingQueries.Add(Text(parameter, "name"));
        }

        foreach (JsonNode? item in targetParams)
        {
            JsonObject parameter = item!.AsObject();
            string? name = Text(parameter, "name");
            string? location = Text(parameter, "in");
            targetIndex.TryAdd((name, location), parameter);
            if (location == "query" && !incomingQueries.Contains(name))
                parameter["required"] = false;
        }

        foreach (JsonNode? item in sourceParams)
        {
            JsonObject parameter = item!.AsObject();
            var key = (Text(parameter, "name"), Text(parameter, "in"));
            targetIndex.TryGetValue(key, out JsonObject? existing);
            if (existing is null)
            {
                var copy = (JsonObject)parameter.DeepClone();
                if (Text(copy, "in") == "query") copy["required"] = false;
                targetParams.Add((System.Text.Json.Nodes.JsonNode?)copy);
                targetIndex.Add(key, copy);
            }
            else
            {
                existing["required"] = (existing["required"]?.GetValue<bool>() ?? false) && (parameter["required"]?.GetValue<bool>() ?? false);
                JsonObject incomingSchema = ParameterSchema(parameter);
                if (!existing.ContainsKey("content") && parameter.ContainsKey("content"))
                {
                    JsonObject schema = ParameterSchema(existing);
                    existing.Remove("schema");
                    existing["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = schema } };
                }
                Union(ParameterSchema(existing), incomingSchema);
            }
        }
        JsonNode targetMedia = target["responses"]!["200"]!["content"]!["application/json"]!;
        Union((JsonObject)targetMedia["schema"]!, (JsonObject)source["responses"]!["200"]!["content"]!["application/json"]!["schema"]!);
        if (target["requestBody"] is JsonObject targetBody && source["requestBody"] is JsonObject sourceBody)
        {
            targetBody["required"] = targetBody["required"]!.GetValue<bool>() && sourceBody["required"]!.GetValue<bool>();
            foreach ((string contentType, JsonNode? media) in (JsonObject)sourceBody["content"]!)
            {
                if (targetBody["content"]![contentType] is JsonObject existingMedia)
                {
                    Union((JsonObject)existingMedia["schema"]!, (JsonObject)media!["schema"]!);
                    if (media!["encoding"] is JsonObject sourceEncoding)
                    {
                        if (existingMedia["encoding"] is not JsonObject) existingMedia["encoding"] = new JsonObject();
                        foreach ((string name, JsonNode? encoding) in sourceEncoding) existingMedia["encoding"]![name] = encoding!.DeepClone();
                    }
                }
                else targetBody["content"]![contentType] = media!.DeepClone();
            }
        }
    }

    private static JsonObject ParameterSchema(JsonObject parameter) => (JsonObject)(parameter["schema"] ?? parameter["content"]!["application/json"]!["schema"]!);

    private void Union(JsonObject target, JsonObject incoming)
    {
        if (JsonNode.DeepEquals(target, incoming)) return;
        JsonArray values;
        if (target["anyOf"] is JsonArray alternatives)
        {
            if (target.Count != 1)
            {
                target.Clear();
                target["anyOf"] = alternatives;
            }
            // A shared endpoint may have hundreds of distinct node references.
            if (alternatives.Count >= 12 && SimpleReference(incoming) is string reference)
            {
                if (!_unionReferences.TryGetValue(alternatives, out HashSet<string>? references))
                {
                    references = new HashSet<string>(StringComparer.Ordinal);
                    foreach (JsonNode? choice in alternatives)
                        if (SimpleReference(choice) is string existing)
                            references.Add(existing);
                    _unionReferences.Add(alternatives, references);
                }
                if (!references.Add(reference)) return;
            }
            else
            {
                foreach (JsonNode? choice in alternatives)
                    if (JsonNode.DeepEquals(choice, incoming)) return;
            }
            values = alternatives;
        }
        else
        {
            values = new JsonArray(target.DeepClone());
            target.Clear();
            target["anyOf"] = values;
        }
        values.Add(incoming.DeepClone());
    }

    private static string? SimpleReference(JsonNode? node) =>
        node is JsonObject { Count: 1 } obj && obj["$ref"] is JsonValue value && value.TryGetValue(out string? reference) ? reference : null;

    private static void AddQuery(JsonArray parameters, string name, JsonObject schema)
    {
        parameters.Add((System.Text.Json.Nodes.JsonNode?)new JsonObject { ["name"] = name, ["in"] = "query", ["schema"] = schema });
    }
}
