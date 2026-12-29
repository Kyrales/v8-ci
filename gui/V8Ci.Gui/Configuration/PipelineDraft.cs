using System.Text.Json.Nodes;

namespace V8Ci.Gui.Configuration;

public sealed record PipelineDraftStep(string Id, string Kind, string? Block, IReadOnlyList<string> Needs, string? Database, string? Tag, string? Untag)
{
    public GatewayDraft? Gateway { get; init; }
    internal string? ExecutionId { get; init; }
    internal IReadOnlyList<string> InvalidFields { get; init; } = [];
}

public sealed class PipelineDraft(ConfigurationForm form, string name)
{
    private const string VisualBlock = "$visualBlock";
    public const string JoinTarget = "@join";
    internal const string ResultStart = "@result";
    internal const string BranchBefore = "@branch:";
    internal const string CloneRoot = "@clone";
    private readonly string[] path = ["pipelines", name];
    private readonly Stack<(string[] Field, JsonNode? Before, JsonNode? Expected)> undo = new();
    private readonly Stack<(string[] Field, JsonNode? Before, JsonNode? Expected)> redo = new();

    public string Name { get; } = name;
    public bool CanUndo => undo.Count > 0;
    public bool CanRedo => redo.Count > 0;
    public bool CanEdit => form.ReadValue(["version"])?.ToString() == "2";
    internal static JsonObject SimpleTemplate() => (JsonObject)JsonNode.Parse("""
        {"steps":[
          {"id":"prepare","step":"v8.prepare","timeout":"8m"},
          {"id":"vanessa-1","step":"v8.test.va","needs":["prepare"],"timeout":"15m"},
          {"id":"syntax","step":"v8.syntax","needs":["prepare"],"timeout":"20m"},
          {"id":"yaxunit","step":"v8.test.yaxunit","needs":["prepare"],"timeout":"4m"},
          {"id":"report-publish","step":"report.publish","needs":["vanessa-1","syntax","yaxunit"]},
          {"id":"cleanup","step":"v8.cleanup"}
        ]}
        """)!;

    internal static int Phase(string kind) => kind switch
    {
        "v8.prepare" => 0,
        "v8.syntax" or "v8.test.yaxunit" or "v8.test.va" or "sonar.scan" => 1,
        "v8.cleanup" => 3,
        _ => 2
    };
    public string Description => (form.ReadValue(path) as JsonObject)?["description"]?.GetValue<string>() ?? "";
    public IReadOnlyList<PipelineDraftStep> Steps
    {
        get
        {
            var source = form.ReadValue(path);
            var nodes = Nodes(Expand(source)).ToArray();
            var legacy = source is JsonArray;
            var groupedVa = nodes.Count(node => Text(node, "step") == "v8.test.va") > 1 ||
                nodes.Any(node => Text(node, "step") == "v8.test.va" && (!string.IsNullOrWhiteSpace(Text(node, "tag")) || !string.IsNullOrWhiteSpace(Text(node, "untag"))));
            var vaIndex = 0;
            return nodes.Select(node =>
            {
                var step = ReadStep(node);
                return step with
                {
                    ExecutionId = !legacy ? step.Id : step.Kind == "v8.test.va" && groupedVa ? $"v8.test.va.{++vaIndex}" : step.Kind
                };
            }).ToArray();
        }
    }

    private static PipelineDraftStep ReadStep(JsonObject node)
    {
        var kind = Text(node, "step")!;
        return new(Text(node, "id")!, kind, Text(node, "block"), Needs(node),
            Text(node, "database"), Text(node, "tag"), Text(node, "untag"))
        {
            Gateway = kind == "gateway" ? ReadGatewayNode(node) : null,
            InvalidFields = InvalidFields(node).ToArray()
        };
    }

    internal static int Phase(PipelineDraftStep step) => step.Gateway?.Phase switch
    {
        "prepare" => 0, "checks" => 1, "result" => 2, _ => Phase(step.Kind)
    };

    public GatewayDraft ReadGateway(string id) => ReadGatewayNode(FindStep(Preview(), id));

    public void SetGateway(string id, GatewayDraft value) => Change(draft =>
        WriteGatewayRoutes(draft, id, value));

    internal void SetGatewayTarget(string id, bool yes, string target) => Change(draft =>
    {
        var gate = ReadGatewayNode(FindStep(draft, id));
        WriteGatewayRoutes(draft, id, gate with
        {
            Yes = yes ? [..gate.Yes.Append(target).Distinct()] : gate.Yes.Where(item => item != target).ToArray(),
            No = yes ? gate.No.Where(item => item != target).ToArray() : [..gate.No.Append(target).Distinct()]
        });
    });

    private static void WriteGatewayRoutes(JsonObject draft, string id, GatewayDraft value, string? commonTarget = null)
    {
        var targets = value.Yes.Concat(value.No).ToHashSet(StringComparer.Ordinal);
        if (commonTarget is not null) targets.Add(commonTarget);
        foreach (var node in Nodes(draft).Where(node => Text(node, "step") == "gateway" && Text(node, "id") != id))
        {
            var gate = ReadGatewayNode(node);
            if (!gate.Yes.Any(targets.Contains) && !gate.No.Any(targets.Contains)) continue;
            WriteGateway(node, gate with
            {
                Yes = gate.Yes.Where(target => !targets.Contains(target)).ToArray(),
                No = gate.No.Where(target => !targets.Contains(target)).ToArray()
            });
        }
        WriteGateway(FindStep(draft, id), value);
    }

    internal string InsertGateway(string? afterId, int phase)
    {
        string? id = null;
        Change(draft =>
        {
            id = NewStageId(draft, "gateway");
            var list = StepsArray(draft);
            var node = new JsonObject { ["id"] = id, ["step"] = "gateway" };
            var inputs = afterId is null ? [] : new[] { afterId };
            WriteGateway(node, new(GatewayPhase(phase), "Шлюз", inputs, inputs, [], []));
            var index = afterId is null
                ? Nodes(draft).TakeWhile(item => NodePhase(item) < phase).Count()
                : list.IndexOf(FindBlock(draft, afterId)[^1]) + 1;
            list.Insert(index, node);
        });
        return id!;
    }

    public void SetCommonContinuation(string gateId, string targetId, bool shared) => Change(draft =>
    {
        var node = FindStep(draft, gateId);
        var gate = ReadGatewayNode(node);
        var target = FindBlock(draft, targetId);
        if (gate.Yes.Contains(targetId) || gate.Yes.Length == 0)
            throw new InvalidOperationException("Выберите отдельный этап после ветки «Да».");
        var yesPath = shared ? null : BranchStages(draft, gate.Yes);
        WriteGatewayRoutes(draft, gateId, gate with
        {
            No = shared ? gate.No.Where(id => id != targetId).ToArray() : [..gate.No.Where(id => id != targetId), targetId]
        }, shared ? targetId : null);
        foreach (var member in target)
            member["needs"] = Names(yesPath is null ? Needs(member).Concat(gate.Yes).Distinct() : Needs(member).Except(yesPath));
    });

    private static HashSet<string> BranchStages(JsonObject draft, IEnumerable<string> roots)
    {
        var nodes = Nodes(draft).ToArray();
        var gatewayOutputs = nodes.Where(node => Text(node, "step") == "gateway")
            .ToDictionary(GroupId, node => NamesAt(node, "then").Concat(NamesAt(node, "else")), StringComparer.Ordinal);
        var controlled = gatewayOutputs.Values.SelectMany(outputs => outputs).ToHashSet(StringComparer.Ordinal);
        var children = nodes.Where(node => !controlled.Contains(GroupId(node)))
            .SelectMany(node => Needs(node).Select(parent => (Parent: parent, Child: GroupId(node))))
            .ToLookup(edge => edge.Parent, edge => edge.Child, StringComparer.Ordinal);
        var reachable = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>(roots);
        while (pending.TryPop(out var id))
        {
            if (!reachable.Add(id)) continue;
            foreach (var child in children[id]) pending.Push(child);
            if (gatewayOutputs.TryGetValue(id, out var outputs))
                foreach (var child in outputs) pending.Push(child);
        }
        return reachable;
    }

    private static string[] ReferenceFields(JsonObject node) =>
        Text(node, "step") == "gateway" ? ["needs", "success_of", "then", "else"] : ["needs"];

    private static bool InvalidReferenceList(JsonObject node, string key) =>
        node.TryGetPropertyValue(key, out var value) &&
        (value is not JsonArray list || list.Any(item => item is not JsonValue scalar || !scalar.TryGetValue<string>(out _)));

    private static IEnumerable<string> InvalidFields(JsonObject node)
    {
        foreach (var key in ReferenceFields(node))
            if (InvalidReferenceList(node, key))
                yield return key;
        if (Text(node, "step") == "gateway")
            foreach (var key in new[] { "phase", "name" })
                if (node.ContainsKey(key) && ReadString(node[key]) is null)
                    yield return key;
    }

    private static string? ReadString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string[] NamesAt(JsonObject node, string key) =>
        (node[key] as JsonArray)?.OfType<JsonValue>().Select(value => value.TryGetValue<string>(out var name) ? name : null)
            .OfType<string>().ToArray() ?? [];

    private static GatewayDraft ReadGatewayNode(JsonObject node)
    {
        if (Text(node, "step") != "gateway") throw new InvalidOperationException("Выберите шлюз.");
        var needs = Needs(node);
        return new(ReadString(node["phase"]) ?? "", ReadString(node["name"]), needs,
            node.ContainsKey("success_of") ? NamesAt(node, "success_of") : needs,
            NamesAt(node, "then"), NamesAt(node, "else"));
    }

    private static void WriteGateway(JsonObject node, GatewayDraft value)
    {
        node["phase"] = value.Phase;
        if (string.IsNullOrWhiteSpace(value.Name)) node.Remove("name");
        else node["name"] = value.Name.Trim();
        node["needs"] = Names(value.Needs);
        if (value.Checked.ToHashSet(StringComparer.Ordinal).SetEquals(value.Needs))
            node.Remove("success_of");
        else node["success_of"] = Names(value.Checked);
        if (value.Yes.Length == 0) node.Remove("then");
        else node["then"] = Names(value.Yes);
        if (value.No.Length == 0) node.Remove("else");
        else node["else"] = Names(value.No);
    }

    private static GatewayDraft WithGatewayInputs(GatewayDraft gate, string[] needs,
        string? replaced = null, string[]? replacements = null)
    {
        var checkedInputs = gate.Checked.ToHashSet(StringComparer.Ordinal).SetEquals(gate.Needs)
            ? needs
            : gate.Checked.SelectMany(input => input == replaced ? replacements ?? [] : [input])
                .Where(needs.Contains).Distinct().ToArray();
        return gate with { Needs = needs, Checked = checkedInputs };
    }

    private static int Phase(GatewayDraft gate) => gate.Phase switch
    {
        "prepare" => 0, "checks" => 1, "result" => 2, _ => -1
    };

    internal static string GatewayPhase(int phase) => phase switch
    {
        0 => "prepare", 1 => "checks", 2 => "result",
        _ => throw new ArgumentOutOfRangeException(nameof(phase))
    };

    private static int NodePhase(JsonObject node) => Text(node, "step") == "gateway"
        ? Phase(ReadGatewayNode(node)) : Phase(Text(node, "step")!);

    public bool Contains(string id) => Steps.Any(node => node.Id == id || node.Block == id);

    public string? Predecessor(string id)
    {
        var node = Steps.FirstOrDefault(step => step.Id == id || step.Block == id);
        return node?.Needs.Count == 1 ? node.Needs[0] : null;
    }

    public string Insert(string kind, string? afterId)
    {
        if (!PipelineEditor.Kinds.Contains(kind)) throw new ArgumentException("Неизвестный вид этапа.", nameof(kind));
        string? identity = null;
        Change(draft =>
        {
            if (kind != "v8.test.va" && Nodes(draft).Any(node => Text(node, "step") == kind) && kind != "exec")
                throw new InvalidOperationException("Этот этап уже есть в конвейере.");
            identity = NewStageId(draft, kind);
            var node = new JsonObject { ["id"] = identity, ["step"] = kind };
            if (kind == "v8.test.va")
            {
                node[VisualBlock] = true;
                node["block"] = identity;
            }
            InsertNodes(draft, [node], identity, afterId);
        });
        return identity!;
    }

    public void Move(string id, string? afterId) => Move(id, afterId, null);

    internal void Move(string id, string? afterId, int? gatewayPhase) => Change(draft =>
    {
        if (id == afterId) return;
        var block = FindBlock(draft, id);
        GuardRemoval(draft, block, moving: true);
        if (Text(block[0], "step") == "gateway" && gatewayPhase is { } phase)
        {
            var gate = ReadGatewayNode(block[0]);
            var needs = afterId is null
                ? gate.Needs.Where(input => NodePhase(FindBlock(draft, input)[0]) < phase).ToArray()
                : gate.Needs.Append(afterId).Distinct().ToArray();
            WriteGateway(block[0], WithGatewayInputs(gate, needs) with { Phase = GatewayPhase(phase) });
            var list = StepsArray(draft);
            list.Remove(block[0]);
            var position = afterId is null
                ? Nodes(draft).TakeWhile(node => NodePhase(node) < phase).Count()
                : list.IndexOf(FindBlock(draft, afterId)[^1]) + 1;
            list.Insert(position, block[0]);
            return;
        }
        if (Nodes(draft).Any(node => Text(node, "step") == "gateway"))
        {
            var list = StepsArray(draft);
            if (afterId == ResultStart)
            {
                var previousResults = Nodes(draft).Where(node => NodePhase(node) == 2)
                    .Select(GroupId).ToHashSet(StringComparer.Ordinal);
                foreach (var node in block)
                    node["needs"] = Names(Needs(node).Where(parent => !previousResults.Contains(parent)));
            }
            else if (afterId is { } anchorId && IsStageAnchor(anchorId))
            {
                var anchor = FindBlock(draft, anchorId);
                var gates = Nodes(draft).Where(node => Text(node, "step") == "gateway").Select(ReadGatewayNode).ToArray();
                if (!CanAttachOrdinaryStageAfter(GroupId(anchor[0]), Text(anchor[0], "step") == "gateway", gates))
                    throw new InvalidOperationException("Настройте эту связь в свойствах шлюза.");
                var guarded = gates.SelectMany(gate => gate.Yes.Concat(gate.No)).ToHashSet(StringComparer.Ordinal);
                var previous = Needs(block[0]);
                var ordinary = Nodes(draft).Except(block).Where(node => Text(node, "step") != "gateway").ToArray();
                foreach (var node in ordinary.Where(node => Needs(node).Contains(id) &&
                    (!guarded.Contains(id) || anchor.Contains(node))))
                    node["needs"] = Names(Needs(node).SelectMany(parent => parent == id ? previous : [parent]).Distinct());
                var movedKind = Text(block[0], "step");
                var anchorIsTest = IsTest(Text(anchor[0], "step"));
                foreach (var successor in ordinary.Except(anchor))
                {
                    var successorId = GroupId(successor);
                    if (guarded.Contains(successorId) && previous.Contains(successorId)) continue;
                    if (Needs(successor).Contains(anchorId) ||
                        (anchorIsTest && !IsTest(movedKind) && Text(successor, "step") == "report.publish"))
                        AppendNeed(successor, id);
                }
                var earlier = Nodes(draft).Where(node => NodePhase(node) < NodePhase(block[0]))
                    .Select(GroupId).ToHashSet(StringComparer.Ordinal);
                foreach (var node in block)
                    node["needs"] = Names(Needs(node).Where(parent => earlier.Contains(parent) || guarded.Contains(parent))
                        .Append(anchorId).Distinct());
            }
            else if (afterId == CloneRoot)
            {
                foreach (var node in block) node["needs"] = Names([]);
            }
            else if (IsCheckStart(afterId))
            {
                var steps = Nodes(draft).Select(ReadStep).ToLookup(step => step.Block ?? step.Id, StringComparer.Ordinal);
                if (!CanMoveToCheckStart(GroupId(block[0]), steps))
                    throw new InvalidOperationException("Настройте эту связь в свойствах шлюза.");
                foreach (var node in block)
                    node["needs"] = Names(EarlierNeeds(ReadStep(node), steps));
            }
            var position = afterId switch
            {
                null or CloneRoot => 0,
                ResultStart => Nodes(draft).TakeWhile(node => NodePhase(node) < 2).Count(),
                JoinTarget => Nodes(draft).TakeWhile(node => Text(node, "step") != "v8.cleanup").Count(),
                _ when afterId.StartsWith(BranchBefore, StringComparison.Ordinal) =>
                    afterId.Length == BranchBefore.Length
                        ? Nodes(draft).TakeWhile(node => NodePhase(node) < 2).Count()
                        : list.IndexOf(FindBlock(draft, afterId[BranchBefore.Length..])[0]),
                _ => list.IndexOf(FindBlock(draft, afterId)[^1]) + 1
            };
            position -= block.Count(node => list.IndexOf(node) < position);
            foreach (var node in block) list.Remove(node);
            foreach (var node in block) list.Insert(position++, node);
            return;
        }
        Unlink(draft, block);
        InsertNodes(draft, block, GroupId(block[0]), afterId);
    });

    internal static bool IsStageAnchor(string id) =>
        id is not (CloneRoot or ResultStart or JoinTarget) && !IsCheckStart(id);

    internal static bool IsCheckStart(string? target) =>
        target?.StartsWith(BranchBefore, StringComparison.Ordinal) == true;

    private static string[] ResultStartParents(IEnumerable<PipelineDraftStep> steps)
    {
        var before = steps.Where(step => Phase(step) < 2).ToArray();
        var ancestors = before.SelectMany(step => step.Needs).ToHashSet(StringComparer.Ordinal);
        return before.Select(step => step.Block ?? step.Id).Distinct().Where(id => !ancestors.Contains(id)).ToArray();
    }

    internal static bool CanInsertAtResultStart(IEnumerable<PipelineDraftStep> steps)
    {
        var stages = steps.ToArray();
        var parents = ResultStartParents(stages);
        return !stages.Any(step => step.Gateway is { } gate && gate.Needs.Any(parents.Contains));
    }

    internal static bool CanAttachOrdinaryStageAfter(string anchorId, bool anchorIsGateway, IEnumerable<GatewayDraft> gates) =>
        !anchorIsGateway && gates.All(gate => !gate.Needs.Contains(anchorId));

    private static IEnumerable<string> EarlierNeeds(PipelineDraftStep step, ILookup<string, PipelineDraftStep> steps) =>
        step.Needs.Where(parent => steps[parent].All(item => Phase(item) < Phase(step)));

    internal static bool CanMoveToCheckStart(string id, IEnumerable<PipelineDraftStep> steps) =>
        CanMoveToCheckStart(id, steps.ToLookup(step => step.Block ?? step.Id, StringComparer.Ordinal));

    private static bool CanMoveToCheckStart(string id, ILookup<string, PipelineDraftStep> steps)
    {
        var prepare = steps.SelectMany(group => group).FirstOrDefault(step => step.Kind == "v8.prepare");
        if (prepare is null) return true;
        var gateways = steps.SelectMany(group => group).Where(step => step.Gateway is not null).ToArray();
        if (CanAttachOrdinaryStageAfter(prepare.Id, false, gateways.Select(step => step.Gateway!))) return true;
        var controllers = gateways.SelectMany(step => step.Gateway!.Yes.Concat(step.Gateway.No)
            .Select(target => (Target: target, Controller: step.Id)))
            .ToLookup(route => route.Target, route => route.Controller, StringComparer.Ordinal);

        foreach (var step in steps[id].Where(step => Phase(step) == 1))
        {
            var retained = EarlierNeeds(step, steps).ToArray();
            if (!IsTest(step.Kind) && !retained.Contains(prepare.Id)) continue;
            // The test still consumes preparation. A retained path to preparation keeps that edge indirect.
            var pending = new Stack<string>(retained.Where(parent => parent != prepare.Id).Concat(controllers[id]));
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (pending.TryPop(out var parent))
            {
                if (!visited.Add(parent)) continue;
                if (parent == prepare.Id) break;
                foreach (var ancestor in steps[parent].SelectMany(item => item.Needs).Concat(controllers[parent]))
                    pending.Push(ancestor);
            }
            if (!visited.Contains(prepare.Id)) return false;
        }
        return true;
    }

    private static bool IsTest(string? kind) => kind is "v8.syntax" or "v8.test.yaxunit" or "v8.test.va";

    public void Remove(string id) => Change(draft =>
    {
        var block = FindBlock(draft, id);
        GuardRemoval(draft, block, moving: false);
        Unlink(draft, block);
    });

    public void SetDescription(string text) => Change(draft =>
    {
        if (string.IsNullOrWhiteSpace(text)) draft.Remove("description");
        else draft["description"] = text;
    });

    public string AddStream(string blockId)
    {
        string? identity = null;
        Change(draft =>
        {
            var block = FindBlock(draft, blockId);
            if (Text(block[0], "step") != "v8.test.va")
                throw new InvalidOperationException("Потоки доступны в блоке Vanessa.");
            var id = GroupId(block[0]);
            identity = NewStageId(draft, "v8.test.va");
            var list = StepsArray(draft);
            var stream = new JsonObject
            {
                ["id"] = identity, ["step"] = "v8.test.va", ["block"] = id, ["needs"] = Names(Needs(block[0])),
            };
            if (block[0].ContainsKey(VisualBlock)) stream[VisualBlock] = true;
            list.Insert(list.IndexOf(block[^1]) + 1, stream);
        });
        return identity!;
    }

    public string? RemoveStream(string blockId, string streamId)
    {
        string? remaining = null;
        Change(draft =>
        {
            var block = FindBlock(draft, blockId);
            var stream = block.FirstOrDefault(node => Text(node, "id") == streamId)
                ?? throw new InvalidOperationException("Поток не найден.");
            if (block.Length == 1) Unlink(draft, block);
            else
            {
                remaining = Text(block.First(node => node != stream), "id");
                StepsArray(draft).Remove(stream);
            }
        });
        var next = Steps.FirstOrDefault(step => step.Id == remaining);
        return next?.Block ?? next?.Id;
    }

    public JsonNode? ReadSetting(string id, string key) =>
        Nodes(Preview()).FirstOrDefault(node => Text(node, "id") == id)?[key]?.DeepClone();

    public void SetSetting(string id, string key, JsonNode? value) => Change(draft =>
    {
        if (key is not ("timeout" or "retry" or "tag" or "untag" or "extensions" or "command" or "args" or "cwd" or "env"))
            throw new ArgumentException("Неизвестная настройка этапа.", nameof(key));
        var node = FindStep(draft, id);
        if (value is null) node.Remove(key);
        else node[key] = value.DeepClone();
    }, keepLegacy: true);

    private string[] InfobasePath(string profile) =>
        profile.Length > 0 && form.ReadValue(["profiles", profile, "infobase"]) is not null
            ? ["profiles", profile, "infobase"] : ["infobase"];

    private JsonObject? ProfileBase(string profile) => form.ReadValue(InfobasePath(profile)) as JsonObject;

    internal string[] ServerProfiles()
    {
        var profiles = (form.ReadValue(["profiles"]) as JsonObject)?.Select(pair => pair.Key) ?? [];
        return profiles.Prepend("").Where(profile => ProfileBase(profile)?["type"]?.ToString() == "server").ToArray();
    }

    internal string[] KnownDatabases() => ServerProfiles()
        .SelectMany(profile => (ProfileBase(profile)?["databases"] as JsonObject)?
            .SelectMany(pair => (pair.Value?.ToString() ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) ?? [])
        .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    private static string? DatabaseKey(string kind) => kind switch
    {
        "v8.prepare" => "prepare", "v8.syntax" => "syntax", "v8.test.yaxunit" => "yaxunit", "v8.test.va" => "va", _ => null
    };

    private int VanessaIndex(string id) =>
        Array.FindIndex(Nodes(Preview()).Where(node => Text(node, "step") == "v8.test.va").ToArray(), node => Text(node, "id") == id);

    internal void SetProfileDatabase(string id, string profile, string? name)
    {
        if (!CanEdit) throw new InvalidOperationException("Для изменения схемы нужна конфигурация версии 2.");
        var infobase = ProfileBase(profile);
        if (infobase?["type"]?.ToString() != "server")
            throw new InvalidOperationException("Выберите серверный профиль.");
        var node = FindStep(Preview(), id);
        var key = DatabaseKey(Text(node, "step")!) ?? throw new InvalidOperationException("Этап не использует серверную базу.");
        string[] field = [..InfobasePath(profile), "databases", key];
        var before = form.ReadValue(field);
        var value = name?.Trim() ?? "";
        if (key == "va")
        {
            if (before?.ToString().Contains("${", StringComparison.Ordinal) == true)
                throw new InvalidOperationException("Список баз Vanessa задан через переменную окружения. Измените её значение в разделе «Проект», чтобы сохранить назначения остальных потоков.");
            if (value.Contains(',')) throw new InvalidOperationException("Укажите одно имя серверной базы.");
            var slot = VanessaIndex(id);
            var names = (before?.ToString() ?? "").Split(',', StringSplitOptions.TrimEntries).ToList();
            while (names.Count <= slot) names.Add("");
            if (names[slot] == value) return;
            names[slot] = value;
            value = string.Join(", ", names);
        }
        else if ((before?.ToString() ?? "") == value) return;
        JsonNode? updated = JsonValue.Create(value);
        if (profile.Length > 0 && field[0] == "infobase")
        {
            // A named profile may inherit its connection until the first profile-specific edit.
            var assignments = infobase["databases"] as JsonObject ?? new JsonObject();
            infobase["databases"] ??= assignments;
            assignments[key] = updated;
            field = ["profiles", profile, "infobase"];
            before = form.ReadValue(field);
            updated = infobase;
        }
        Save(field, updated);
        undo.Push((field, before, form.ReadValue(field)));
        redo.Clear();
    }

    internal string? DatabaseForProfile(PipelineDraftStep step, string profile)
    {
        var key = DatabaseKey(step.Kind);
        if (key is null) return null;
        var name = (ProfileBase(profile)?["databases"] as JsonObject)?[key]?.ToString();
        if (key == "va")
        {
            var index = VanessaIndex(step.Id);
            name = index >= 0 ? name?.Split(',', StringSplitOptions.TrimEntries).ElementAtOrDefault(index) : null;
        }
        return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
    }

    public (string? Value, string? Tooltip) EffectiveDatabase(PipelineDraftStep step)
    {
        var values = ServerProfiles().Select(profile =>
            (Key: profile.Length == 0 ? "Проект" : profile, Database: DatabaseForProfile(step, profile))).ToArray();
        if (values.All(item => item.Database is null)) return (null, null);
        if (values[0].Database is { } first && values.All(item => string.Equals(item.Database, first, StringComparison.OrdinalIgnoreCase)))
            return (first, null);
        return (null, "Зависит от профиля\n" + string.Join("\n", values.Select(item => item.Key + " — " + (item.Database ?? "не задана"))));
    }

    public void Undo() => Restore(undo, redo);
    public void Redo() => Restore(redo, undo);
    public void ClearHistory() { undo.Clear(); redo.Clear(); }

    private void Restore(Stack<(string[] Field, JsonNode? Before, JsonNode? Expected)> source, Stack<(string[] Field, JsonNode? Before, JsonNode? Expected)> destination)
    {
        if (!source.TryPeek(out var item)) return;
        var current = form.ReadValue(item.Field);
        if (!JsonNode.DeepEquals(current, item.Expected))
        {
            source.Pop();
            throw new InvalidOperationException("Настройка уже изменена в другом конвейере или разделе «Проект».");
        }
        Save(item.Field, item.Before);
        source.Pop();
        destination.Push((item.Field, current, form.ReadValue(item.Field)));
    }

    private void Change(Action<JsonObject> action, bool keepLegacy = false)
    {
        if (!CanEdit) throw new InvalidOperationException("Для изменения схемы нужна конфигурация версии 2.");
        var before = form.ReadValue(path);
        var draft = Expand(before);
        var invalidField = Nodes(draft).SelectMany(InvalidFields).FirstOrDefault();
        if (invalidField is not null)
            throw new InvalidOperationException(InvalidFieldMessage(invalidField));
        var originalDraft = keepLegacy && before is JsonArray ? (JsonObject)draft.DeepClone() : null;
        action(draft);
        JsonNode result = draft;
        if (originalDraft is not null && before is JsonArray legacy)
        {
            var oldNodes = Nodes(originalDraft).ToArray();
            var newNodes = Nodes(draft).ToArray();
            var copy = (JsonArray)legacy.DeepClone();
            for (var index = 0; index < newNodes.Length; index++)
            {
                if (JsonNode.DeepEquals(oldNodes[index], newNodes[index])) continue;
                var changed = copy[index] as JsonObject ?? new JsonObject { ["step"] = Text(newNodes[index], "step") };
                if (copy[index] is not JsonObject) copy[index] = changed;
                foreach (var key in new[] { "timeout", "retry", "tag", "untag", "extensions", "command", "args", "cwd", "env" })
                {
                    if (JsonNode.DeepEquals(oldNodes[index][key], newNodes[index][key])) continue;
                    if (newNodes[index][key] is { } value) changed[key] = value.DeepClone();
                    else changed.Remove(key);
                }
            }
            result = copy;
        }
        else
        {
            ValidateDraft(draft);
            WriteDirectNeeds(draft);
            if (draft.IndexOf("description") > draft.IndexOf("steps"))
            {
                var description = draft["description"]?.DeepClone();
                draft.Remove("description");
                draft.Insert(draft.IndexOf("steps"), "description", description);
            }
        }
        if (JsonNode.DeepEquals(before, result) &&
            (before is not JsonObject previous || result is not JsonObject current ||
                previous.IndexOf("description") == current.IndexOf("description"))) return;
        Save(path, result);
        undo.Push((path, before, form.ReadValue(path)));
        redo.Clear();
    }

    private static void ValidateDraft(JsonObject draft)
    {
        var nodes = Nodes(draft).ToArray();
        var groups = nodes.GroupBy(GroupId).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var remaining = groups.ToDictionary(group => group.Key, group => Needs(group.Value).ToList(), StringComparer.Ordinal);
        var owned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, node) in groups.Where(pair => Text(pair.Value, "step") == "gateway"))
        {
            var gate = ReadGatewayNode(node);
            var phase = Phase(gate);
            var targets = gate.Yes.Concat(gate.No).ToArray();
            if (phase < 0 || gate.Checked.Except(gate.Needs).Any() ||
                gate.Needs.Distinct().Count() != gate.Needs.Length || gate.Checked.Distinct().Count() != gate.Checked.Length ||
                targets.Any(target => !owned.Add(target)) ||
                gate.Needs.Any(input => input == id || !groups.TryGetValue(input, out var item) || NodePhase(item) > phase) ||
                targets.Any(target => target == id || !groups.TryGetValue(target, out var item) || NodePhase(item) < phase || NodePhase(item) == 3))
                throw new InvalidOperationException("Проверьте входы, условие и цели шлюза.");
            foreach (var target in targets) remaining[target].Add(id);
        }
        var done = new HashSet<string>(StringComparer.Ordinal);
        while (remaining.Count > 0)
        {
            var ready = remaining.Where(item => item.Value.All(done.Contains)).Select(item => item.Key).ToArray();
            if (ready.Length == 0) throw new InvalidOperationException("Проверьте зависимости этапов. Обнаружен цикл или отсутствует предшественник.");
            foreach (var id in ready) { remaining.Remove(id); done.Add(id); }
        }
        var kinds = nodes.Select(node => Text(node, "step")).ToArray();
        if (kinds.Any(kind => kind is "v8.syntax" or "v8.test.yaxunit" or "v8.test.va") && !kinds.Contains("v8.prepare"))
            throw new InvalidOperationException("Добавьте подготовку базы перед проверками.");
        if (kinds.Contains("report.publish") && !kinds.Any(kind => kind is "v8.syntax" or "v8.test.yaxunit" or "v8.test.va"))
            throw new InvalidOperationException("Для отчёта нужна хотя бы одна проверка.");
        var publication = Array.IndexOf(kinds, "release.publish");
        if (publication >= 0 &&
            (!kinds.Take(publication).Any(kind => kind is "v8.make.cf" or "v8.make.cfe") ||
                kinds.Skip(publication + 1).Any(kind => kind is "v8.make.cf" or "v8.make.cfe")))
            throw new InvalidOperationException("Публикация должна идти после всех этапов сборки CF и CFE.");
    }

    private void Save(string[] field, JsonNode? value)
    {
        if (value is null) form.Remove(field);
        else form.SetValue(field, value);
    }

    private JsonObject Preview() => Expand(form.ReadValue(path));

    private static JsonObject Expand(JsonNode? source)
    {
        if (source is JsonObject expanded)
        {
            var copy = (JsonObject)expanded.DeepClone();
            var nodes = Nodes(copy).ToArray();
            if (nodes.Any(node => string.IsNullOrWhiteSpace(Text(node, "id"))))
                throw new InvalidOperationException("У каждого этапа конвейера должен быть указан идентификатор id. Исправьте YAML в файлах настроек.");
            if (nodes.Select(node => Text(node, "id")).Distinct(StringComparer.Ordinal).Count() != nodes.Length)
                throw new InvalidOperationException("Идентификаторы id этапов должны быть уникальны. Исправьте YAML в файлах настроек.");
            var groups = VisualGroups(nodes);
            foreach (var node in nodes)
            {
                if (Text(node, "step") != "v8.test.va" || node.ContainsKey("block")) continue;
                node["block"] = groups[Text(node, "id")!];
                node[VisualBlock] = true;
            }
            foreach (var node in nodes)
                foreach (var key in ReferenceFields(node))
                    if (node.ContainsKey(key) && !InvalidReferenceList(node, key))
                        node[key] = Names(NamesAt(node, key).Select(id => groups.GetValueOrDefault(id, id)).Distinct());
            return copy;
        }
        var draft = new JsonObject { ["steps"] = new JsonArray() };
        if (source is not JsonArray legacy) return draft;
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var parallel = legacy.OfType<JsonObject>().Any(step => step.ContainsKey("needs"));
        string? previous = null;
        string? vaBlock = null;
        string[] vaNeeds = [];
        foreach (var item in legacy)
        {
            var node = item switch
            {
                JsonObject detailed => (JsonObject)detailed.DeepClone(),
                JsonValue scalar when scalar.TryGetValue<string>(out var kind) => new JsonObject { ["step"] = kind },
                _ => throw new InvalidOperationException("Не удалось прочитать этап конвейера."),
            };
            var step = Text(node, "step") ?? throw new InvalidOperationException("У этапа отсутствует тип.");
            if (Text(node, "id") is not null) throw new InvalidOperationException("Неизвестная форма старого конвейера.");
            var slot = NewStageId(draft, step);
            node["id"] = slot;
            var parents = parallel ? Needs(node) : previous is null ? [] : new[] { previous };
            if (step == "v8.test.va")
            {
                if (vaBlock is null)
                {
                    vaBlock = slot;
                    vaNeeds = parents;
                }
                node["block"] = vaBlock;
                node[VisualBlock] = true;
                parents = vaNeeds;
                previous = vaBlock;
            }
            else previous = slot;
            aliases[step] = previous;
            if (!InvalidReferenceList(node, "needs")) node["needs"] = Names(parents);
            StepsArray(draft).Add(node);
        }
        if (parallel)
            foreach (var node in Nodes(draft))
                if (!InvalidReferenceList(node, "needs"))
                    node["needs"] = Names(Needs(node).Select(id => aliases.GetValueOrDefault(id, id)));
        return draft;
    }

    // Group adjacent streams only when collapsing them keeps every edge visible.
    private static Dictionary<string, string> VisualGroups(JsonObject[] nodes)
    {
        var groups = new Dictionary<string, string>(StringComparer.Ordinal);
        var routes = nodes.Where(node => Text(node, "step") == "gateway").SelectMany(node =>
            NamesAt(node, "then").Select(id => (Id: id, Gate: GroupId(node), Yes: true))
                .Concat(NamesAt(node, "else").Select(id => (Id: id, Gate: GroupId(node), Yes: false))))
            .ToLookup(route => route.Id, route => (route.Gate, route.Yes), StringComparer.Ordinal);
        var checkedBy = nodes.Where(node => Text(node, "step") == "gateway")
            .SelectMany(node => ReadGatewayNode(node).Checked.Select(id => (Id: id, Gate: GroupId(node))))
            .ToLookup(item => item.Id, item => item.Gate, StringComparer.Ordinal);
        var consumers = nodes.SelectMany(node => Needs(node).Select(parent => (Parent: parent, Id: Text(node, "id")!)))
            .ToLookup(edge => edge.Parent, edge => edge.Id, StringComparer.Ordinal);
        JsonObject? previous = null;
        foreach (var node in nodes)
        {
            var id = Text(node, "id")!;
            if (Text(node, "block") is { } block)
                groups[id] = block;
            else if (Text(node, "step") == "v8.test.va" && previous is not null &&
                Needs(previous).ToHashSet(StringComparer.Ordinal).SetEquals(Needs(node)) &&
                routes[Text(previous, "id")!].SequenceEqual(routes[id]) &&
                checkedBy[Text(previous, "id")!].SequenceEqual(checkedBy[id]) &&
                consumers[Text(previous, "id")!].SequenceEqual(consumers[id]))
                groups[id] = groups[Text(previous, "id")!];
            else groups[id] = id;
            previous = Text(node, "step") == "v8.test.va" && !node.ContainsKey("block") ? node : null;
        }
        return groups;
    }

    private static void WriteDirectNeeds(JsonObject draft)
    {
        var nodes = Nodes(draft).ToArray();
        var groups = nodes.Where(node => node[VisualBlock]?.GetValue<bool>() == true)
            .ToLookup(GroupId, node => Text(node, "id")!, StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            foreach (var key in ReferenceFields(node))
                if (node.ContainsKey(key))
                    node[key] = Names(NamesAt(node, key).SelectMany(id => groups.Contains(id) ? groups[id] : [id]).Distinct());
            if (node.Remove(VisualBlock)) node.Remove("block");
        }
    }

    private static void AppendNeed(JsonObject node, string id)
    {
        if (Text(node, "step") == "gateway")
        {
            var gate = ReadGatewayNode(node);
            WriteGateway(node, WithGatewayInputs(gate, gate.Needs.Append(id).Distinct().ToArray()));
        }
        else node["needs"] = Names(Needs(node).Append(id).Distinct());
    }

    private static void InsertNodes(JsonObject draft, JsonObject[] items, string identity, string? after)
    {
        var steps = StepsArray(draft);
        var nodes = Nodes(draft).ToArray();
        var gates = nodes.Where(node => Text(node, "step") == "gateway").Select(ReadGatewayNode);
        var prepare = nodes.FirstOrDefault(node => Text(node, "step") == "v8.prepare");
        if ((after is null || IsCheckStart(after)) && prepare is not null &&
            !CanAttachOrdinaryStageAfter(GroupId(prepare), false, gates))
            throw new InvalidOperationException("Настройте эту связь в свойствах шлюза.");

        if (after == ResultStart)
        {
            var results = nodes.Where(node => NodePhase(node) == 2).ToArray();
            var resultIds = results.Select(GroupId).ToHashSet(StringComparer.Ordinal);
            var stages = nodes.Select(ReadStep).ToArray();
            if (!CanInsertAtResultStart(stages))
                throw new InvalidOperationException("Настройте эту связь в свойствах шлюза.");
            var parents = ResultStartParents(stages);
            foreach (var root in results.Where(node => !Needs(node).Any(resultIds.Contains)))
                AppendNeed(root, identity);
            var index = Array.FindIndex(nodes, node => NodePhase(node) >= 2);
            if (index < 0) index = steps.Count;
            foreach (var item in items)
            {
                item["needs"] = Names(parents);
                steps.Insert(index++, item);
            }
            return;
        }
        if (after == CloneRoot || after?.StartsWith(BranchBefore, StringComparison.Ordinal) == true)
        {
            var beforeId = after == CloneRoot ? "" : after[BranchBefore.Length..];
            var first = beforeId.Length == 0 ? nodes.FirstOrDefault(node => NodePhase(node) >= 2)
                : nodes.FirstOrDefault(node => GroupId(node) == beforeId);
            var index = first is null ? steps.Count : steps.IndexOf(first);
            if (prepare is not null) index = Math.Max(index, steps.IndexOf(prepare) + 1);
            foreach (var item in items)
            {
                item["needs"] = Names(prepare is null || after == CloneRoot ? [] : [GroupId(prepare)]);
                steps.Insert(index++, item);
            }
            var results = nodes.Where(node => NodePhase(node) == 2).ToArray();
            var resultIds = results.Select(GroupId).ToHashSet(StringComparer.Ordinal);
            foreach (var result in results.Where(node => !Needs(node).Any(resultIds.Contains)))
                AppendNeed(result, identity);
            return;
        }
        if (after is null)
        {
            var parents = prepare is null ? [] : new[] { GroupId(prepare) };
            foreach (var item in items) item["needs"] = Names(parents);
            var position = prepare is null ? 0 : steps.IndexOf(prepare) + 1;
            foreach (var item in items) steps.Insert(position++, item);
            return;
        }
        if (after == JoinTarget)
        {
            var predecessors = nodes.SelectMany(Needs).ToHashSet(StringComparer.Ordinal);
            var terminal = nodes.Where(node => Text(node, "step") != "v8.cleanup")
                .Where(node => !predecessors.Contains(GroupId(node))).Select(GroupId).Distinct();
            var cleanup = nodes.FirstOrDefault(node => Text(node, "step") == "v8.cleanup");
            var position = cleanup is null ? steps.Count : steps.IndexOf(cleanup);
            foreach (var item in items)
            {
                item["needs"] = Names(terminal);
                steps.Insert(position++, item);
            }
            return;
        }
        var anchorBlock = FindBlock(draft, after);
        var anchorId = GroupId(anchorBlock[0]);
        if (Text(anchorBlock[0], "step") == "v8.cleanup")
            throw new InvalidOperationException("Очистка должна завершать конвейер.");
        if (!CanAttachOrdinaryStageAfter(anchorId, Text(anchorBlock[0], "step") == "gateway", gates))
            throw new InvalidOperationException("Настройте эту связь в свойствах шлюза.");
        var insert = steps.IndexOf(anchorBlock[^1]) + 1;
        foreach (var node in nodes)
            if (Needs(node).Contains(anchorId))
                node["needs"] = Names(Needs(node).Select(parent => parent == anchorId ? identity : parent));
        foreach (var item in items)
        {
            item["needs"] = Names([anchorId]);
            steps.Insert(insert++, item);
        }
    }

    private static void GuardRemoval(JsonObject draft, JsonObject[] block, bool moving)
    {
        var kind = Text(block[0], "step");
        if (kind == "v8.prepare" && (moving || Nodes(draft).Any(node => Text(node, "step") is "v8.syntax" or "v8.test.yaxunit" or "v8.test.va")))
            throw new InvalidOperationException("Оставьте подготовку перед проверками.");
        if (kind == "v8.cleanup" && moving)
            throw new InvalidOperationException("Очистка должна завершать конвейер после подготовки.");
    }

    private static void Unlink(JsonObject draft, JsonObject[] block)
    {
        var identity = GroupId(block[0]);
        var parents = Needs(block[0]);
        var list = StepsArray(draft);
        var removedGate = Text(block[0], "step") == "gateway" ? ReadGatewayNode(block[0]) : null;
        var roots = removedGate is null ? [] : removedGate.Yes.Concat(removedGate.No).ToArray();
        foreach (var node in block) list.Remove(node);
        foreach (var node in Nodes(draft))
        {
            var needs = Needs(node);
            var root = roots.Contains(GroupId(node));
            var newNeeds = needs.SelectMany(parent => parent == identity ? parents : [parent])
                .Concat(root && !needs.Any(roots.Contains) ? parents : []).Distinct().ToArray();
            if (Text(node, "step") == "gateway")
            {
                var gate = ReadGatewayNode(node);
                var expand = removedGate is not null && gate.Yes.Concat(gate.No).Contains(identity);
                var replacements = expand ? roots.Where(target => target != GroupId(node)).ToArray() : [];
                var yes = gate.Yes.SelectMany(target => target == identity ? replacements : [target]).Distinct().ToArray();
                var no = gate.No.SelectMany(target => target == identity ? replacements : [target]).Distinct().ToArray();
                WriteGateway(node, WithGatewayInputs(gate, newNeeds, identity, parents) with { Yes = yes, No = no });
            }
            else if (root || needs.Contains(identity)) node["needs"] = Names(newNeeds);
        }
    }

    private static JsonObject[] FindBlock(JsonObject draft, string id)
    {
        var node = Nodes(draft).FirstOrDefault(step => Text(step, "id") == id || Text(step, "block") == id)
            ?? throw new InvalidOperationException("Этап не найден.");
        var identity = GroupId(node);
        return Nodes(draft).Where(step => GroupId(step) == identity).ToArray();
    }

    private static JsonObject FindStep(JsonObject draft, string id) =>
        Nodes(draft).FirstOrDefault(node => Text(node, "id") == id)
        ?? throw new InvalidOperationException("Этап не найден.");

    private static string NewStageId(JsonObject draft, string kind)
    {
        var prefix = KindId(kind);
        var numbered = kind is "v8.test.va" or "exec";
        var used = Nodes(draft).SelectMany(node => new[] { Text(node, "id"), Text(node, "block") }).ToHashSet();
        if (!numbered && !used.Contains(prefix)) return prefix;
        for (var index = numbered ? 1 : 2; ; index++)
            if (!used.Contains($"{prefix}-{index}")) return $"{prefix}-{index}";
    }

    private static string KindId(string kind) => kind switch
    {
        "v8.prepare" => "prepare", "v8.syntax" => "syntax", "v8.test.yaxunit" => "yaxunit",
        "v8.test.va" => "vanessa", "sonar.scan" => "sonar", "notify.send" => "notify",
        "v8.make.cf" => "make-cf", "v8.make.cfe" => "make-cfe", "v8.cleanup" => "cleanup",
        _ => kind.Replace('.', '-'),
    };
    private static string GroupId(JsonObject node) => Text(node, "block") ?? Text(node, "id")!;
    private static string? Text(JsonObject node, string key) => node[key]?.GetValue<string>();
    private static JsonArray StepsArray(JsonObject draft) => draft["steps"] as JsonArray ?? throw new InvalidOperationException("В конвейере отсутствует список этапов.");
    private static IEnumerable<JsonObject> Nodes(JsonObject draft) => StepsArray(draft).OfType<JsonObject>();
    internal static string InvalidFieldMessage(string field) => field is "phase" or "name"
        ? $"В поле {field} укажите строковое значение в YAML."
        : $"В поле {field} укажите список строковых идентификаторов этапов в YAML.";
    private static string[] Needs(JsonObject node) => NamesAt(node, "needs");
    private static JsonArray Names(IEnumerable<string> names) => new(names.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray());
}
