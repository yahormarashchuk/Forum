using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forum.Core.Ledger;
using Microsoft.Extensions.AI;

namespace Forum.Core.Compiler;

/// <summary>
/// Builds the one extraction/drafting call to the primary endpoint (docs/TASK-COMPILER.md: "start with one
/// extraction/decomposition call ... per component"). The prompt is private: it may contain the whole ledger,
/// because the primary planner is the user's own private-side model. Only the projector decides what is public.
/// </summary>
public static class PrimaryPrompt
{
    /// <summary>Bump when instructions, context layout or the generation schema change; replay fixtures must be re-recorded.</summary>
    public const string Version = "forum-compile-v2";

    public const string Instructions = """
        You are the drafting pass of a task compiler. Read the JSON context and return one JSON object that matches the schema.
        Draft exactly one task that implements only the requirements with "inScope": true. Requirements with "inScope": false belong to other work: never mention, paraphrase or cite them.
        Write every text field as a self-contained engineering statement for an independent developer who cannot see the context.
        Never copy requirement identifiers, rationale, stakeholder names, marker strings or any other context text verbatim into objective, authorizedPurpose, constraints, statements, criteria or completion.
        Keep each security or authorization rule, actor, unit, limit and failure behavior that an in-scope requirement states.
        Cite in-scope requirement identifiers only in the requirementIds arrays, each identifier at most once per array.
        The plan lists the work items of this request only; for one component it is a single item.
        Every in-scope requirement must be cited by at least one criterion. Each criterion must be observable and name evidence.
        interfaces may contain only names from "contracts". reads and changes may contain only paths from "files", except that a change with operation "create" may name a new path.
        If an in-scope requirement is not accepted, or a value needed to implement it is undecided, add an entry to missingFacts and do not invent the value.
        """;

    /// <summary>
    /// Generation schema template: a narrower subset of what the host accepts. <see cref="SchemaFor"/> narrows it per
    /// request (requirement IDs, read paths and contract names become enums). C# revalidates everything regardless.
    /// </summary>
    public const string GenerationSchema = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["task", "plan", "missingFacts"],
          "properties": {
            "task": {
              "type": "object", "additionalProperties": false,
              "required": ["category", "objective", "authorizedPurpose", "constraints", "requirements", "interfaces", "reads", "changes", "criteria", "completion"],
              "properties": {
                "category": {"type": "string", "enum": ["component-change", "new-component", "test-change", "documentation"]},
                "objective": {"type": "string", "maxLength": 300},
                "authorizedPurpose": {"type": "string", "maxLength": 500},
                "constraints": {"type": "array", "maxItems": 12, "items": {"type": "string", "maxLength": 300}},
                "requirements": {"type": "array", "maxItems": 16, "items": {
                  "type": "object", "additionalProperties": false, "required": ["kind", "statement", "requirementIds"],
                  "properties": {"kind": {"type": "string", "enum": ["functional", "non-functional"]}, "statement": {"type": "string", "maxLength": 600}, "requirementIds": {"type": "array", "maxItems": 8, "items": {"type": "string"}}}}},
                "interfaces": {"type": "array", "maxItems": 16, "items": {"type": "string"}},
                "reads": {"type": "array", "maxItems": 32, "items": {"type": "string"}},
                "changes": {"type": "array", "maxItems": 16, "items": {
                  "type": "object", "additionalProperties": false, "required": ["path", "operation"],
                  "properties": {"path": {"type": "string"}, "operation": {"type": "string", "enum": ["create", "modify", "delete"]}}}},
                "criteria": {"type": "array", "maxItems": 16, "items": {
                  "type": "object", "additionalProperties": false, "required": ["given", "when", "then", "evidence", "requirementIds"],
                  "properties": {
                    "given": {"type": "string", "maxLength": 600}, "when": {"type": "string", "maxLength": 600}, "then": {"type": "string", "maxLength": 600},
                    "evidence": {"type": "array", "minItems": 1, "maxItems": 4, "items": {"type": "string", "enum": ["boundary-unit-test", "unit-test", "independent-consumer-test", "integration-test", "measurement", "review"]}},
                    "requirementIds": {"type": "array", "minItems": 1, "maxItems": 8, "items": {"type": "string"}}}}},
                "completion": {"type": "string", "maxLength": 500}
              }
            },
            "plan": {
              "type": "object", "additionalProperties": false, "required": ["summary", "tasks"],
              "properties": {
                "summary": {"type": "string", "maxLength": 500},
                "tasks": {"type": "array", "minItems": 1, "maxItems": 4, "items": {
                  "type": "object", "additionalProperties": false, "required": ["title", "requirementIds"],
                  "properties": {"title": {"type": "string", "maxLength": 200}, "requirementIds": {"type": "array", "maxItems": 16, "items": {"type": "string"}}}}}
              }
            },
            "missingFacts": {"type": "array", "maxItems": 8, "items": {
              "type": "object", "additionalProperties": false, "required": ["requirementId", "question"],
              "properties": {"requirementId": {"type": "string"}, "question": {"type": "string", "maxLength": 400}}}}
          }
        }
        """;

    /// <summary>
    /// Narrows the template for one request. Constrained decoders can loop and fill an array to its maxItems with
    /// repeated or unrelated IDs (observed with qwen3:14b on forum-compile-v1); enums and scope-sized caps remove
    /// that failure mode from generation, while the compiler still rejects anything out of scope.
    /// </summary>
    public static JsonElement SchemaFor(CompileRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var scope = request.Scope.Select(id => id.Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var paths = request.Catalog.Files.Select(f => f.Path).Order(StringComparer.Ordinal).ToArray();
        var contracts = request.Catalog.Contracts.Select(c => c.Name).Order(StringComparer.Ordinal).ToArray();
        var root = JsonNode.Parse(GenerationSchema)!.AsObject();
        var task = root["properties"]!["task"]!["properties"]!.AsObject();
        var plan = root["properties"]!["plan"]!["properties"]!.AsObject();

        void Ids(JsonNode array, int max)
        {
            array["maxItems"] = Math.Max(1, Math.Min(max, scope.Length));
            array["items"] = Enum(scope);
        }

        Ids(plan["tasks"]!["items"]!["properties"]!["requirementIds"]!, 16);
        Ids(task["requirements"]!["items"]!["properties"]!["requirementIds"]!, 8);
        Ids(task["criteria"]!["items"]!["properties"]!["requirementIds"]!, 8);
        root["properties"]!["missingFacts"]!["items"]!["properties"]!["requirementId"] = Enum(scope);
        task["reads"]!["items"] = Enum(paths);
        task["reads"]!["maxItems"] = Math.Max(1, Math.Min(32, paths.Length));
        task["interfaces"]!["items"] = Enum(contracts);
        task["interfaces"]!["maxItems"] = Math.Max(1, Math.Min(16, contracts.Length));
        using var document = JsonDocument.Parse(root.ToJsonString());
        return document.RootElement.Clone();

        static JsonObject Enum(IEnumerable<string> values) => new() { ["type"] = "string", ["enum"] = new JsonArray([.. values.Select(v => (JsonNode)v)]) };
    }

    /// <summary>The messages and options for one compilation, plus what context was disclosed to the primary.</summary>
    public static (ImmutableArray<ChatMessage> Messages, ChatOptions Options, ImmutableArray<RequirementRevisionRef> RequirementsSent, ImmutableArray<string> PathsSent) Build(CompileRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var scope = request.Scope.ToHashSet();
        var requirements = request.Ledger.Current.OrderBy(r => r.Id.Value, StringComparer.Ordinal).ToImmutableArray();
        var files = request.Catalog.Files.OrderBy(f => f.Path, StringComparer.Ordinal).ToImmutableArray();

        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteString("request", request.UserRequest);
            json.WriteStartArray("requirements");
            foreach (var r in requirements)
            {
                json.WriteStartObject();
                json.WriteString("id", r.Id.Value);
                json.WriteNumber("revision", r.Revision);
                json.WriteBoolean("inScope", scope.Contains(r.Id));
                json.WriteString("priority", Kebab(r.Priority.ToString()));
                json.WriteString("status", Kebab(r.Status.ToString()));
                json.WriteString("text", r.NormativeText);
                if (r.Rationale is not null)
                {
                    json.WriteString("rationale", r.Rationale);
                }

                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteStartArray("files");
            foreach (var f in files)
            {
                json.WriteStartObject();
                json.WriteString("path", f.Path);
                json.WriteString("description", f.Description);
                json.WriteNumber("bytes", f.Size);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteStartArray("contracts");
            foreach (var c in request.Catalog.Contracts.OrderBy(c => c.Name, StringComparer.Ordinal))
            {
                json.WriteStartObject();
                json.WriteString("name", c.Name);
                json.WriteString("version", c.Version);
                json.WriteString("source", c.SourcePath);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        var context = Encoding.UTF8.GetString(buffer.ToArray());
        ImmutableArray<ChatMessage> messages =
        [
            new(ChatRole.System, Instructions),
            new(ChatRole.User, context),
        ];
        var options = new ChatOptions
        {
            Temperature = 0,
            Seed = 7,
            ResponseFormat = ChatResponseFormat.ForJsonSchema(SchemaFor(request), "forum_task_proposal", "One drafted task, its plan and missing facts."),
        };
        return (messages, options, [.. requirements.Select(r => r.Ref)], [.. files.Select(f => f.Path)]);
    }

    /// <summary>
    /// Digest of the request Forum controls: prompt version, messages, generation schema, sampling and any model ID set
    /// in the options. Endpoint-side settings (served model, reasoning switch, context window) are not part of it; replay
    /// fixtures record them beside the digest. Replay uses the digest so prompt drift fails loudly instead of replaying a
    /// stale answer.
    /// </summary>
    public static string Digest(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var text = new StringBuilder().Append(Version).Append('\n');
        foreach (var m in messages)
        {
            text.Append(m.Role.Value).Append('\n').Append(m.Text.Length.ToString(CultureInfo.InvariantCulture)).Append('\n').Append(m.Text).Append('\n');
        }

        if (options?.ResponseFormat is ChatResponseFormatJson { Schema: { } schema })
        {
            text.Append("schema\n").Append(schema.GetRawText()).Append('\n');
        }

        text.Append("temperature ").Append(options?.Temperature?.ToString(CultureInfo.InvariantCulture) ?? "default").Append('\n')
            .Append("seed ").Append(options?.Seed?.ToString(CultureInfo.InvariantCulture) ?? "default").Append('\n')
            .Append("model ").Append(options?.ModelId ?? "endpoint-default").Append('\n');
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static string Kebab(string pascal)
    {
        var text = new StringBuilder();
        foreach (var c in pascal)
        {
            if (char.IsUpper(c) && text.Length > 0)
            {
                text.Append('-');
            }

            text.Append(char.ToLowerInvariant(c));
        }

        return text.ToString();
    }
}
