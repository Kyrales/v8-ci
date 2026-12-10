using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class ComponentDockerFixture
{
    public static async Task<int> RunAsync(string[] args, string path)
    {
        var state = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        var context = state["context"]!.GetValue<string>(); var endpoint = state["endpoint"]!.GetValue<string>();
        var images = state["images"]!.AsArray(); var target = state["targetReference"]!.GetValue<string>();
        var candidateId = state["candidateId"]!.GetValue<string>(); var scenario = state["scenario"]!.GetValue<string>();
        var store = state["imageStore"]?.AsObject() ?? new JsonObject();
        if (state["imageStore"] is null)
        {
            foreach (var row in images) store[row!["id"]!.GetValue<string>()] = row.DeepClone();
            state["imageStore"] = store;
        }
        JsonNode? Find(string reference) => images.FirstOrDefault(row => row!["reference"]!.GetValue<string>() == reference) ?? store[reference];
        void Tag(JsonNode image, string reference)
        {
            var old = images.FirstOrDefault(row => row!["reference"]!.GetValue<string>() == reference); if (old is not null) images.Remove(old);
            var copy = image.DeepClone(); copy["reference"] = reference; images.Add(copy);
        }
        async Task Save() => await File.WriteAllTextAsync(path, state.ToJsonString());
        if (args.SequenceEqual(new[] { "context", "show" })) { Console.WriteLine(context); return 0; }
        if (args.SequenceEqual(new[] { "context", "ls", "--format", "{{json .}}" }))
        { Console.WriteLine(JsonSerializer.Serialize(new { Name = context })); return 0; }
        if (args.SequenceEqual(new[] { "context", "inspect", context }))
        { Console.WriteLine(JsonSerializer.Serialize(new[] { new { Name = context, Endpoints = new { docker = new { Host = endpoint } }, TLSMaterial = new { docker = Array.Empty<string>() }, Storage = new { TLSPath = "" } } })); return 0; }
        if (args.Length < 3 || args[0] != "--context" || args[1] != context) return 3;
        if (args.SequenceEqual(new[] { "--context", context, "info", "--format", "{{json .}}" }))
        {
            Console.WriteLine(JsonSerializer.Serialize(new { OSType = state["engineOs"]?.GetValue<string>() ?? "linux",
                Architecture = state["engineArch"]?.GetValue<string>() ?? "amd64", ID = state["engineId"]?.GetValue<string>() ?? "fixture-engine",
                ServerVersion = state["serverVersion"]?.GetValue<string>() ?? "29.1.1" })); return 0;
        }
        if (args[2] == "image" && args[3] == "ls")
        {
            foreach (var row in (state["imageListRows"]?.AsArray()??images).Where(row => args.Length != 9 || row!["reference"]!.GetValue<string>() == args[8]["reference=".Length..]))
            {
                var reference = row!["reference"]!.GetValue<string>(); var digest = reference.IndexOf('@');
                if(args[^1]=="{{.ID}}") {Console.WriteLine(row["id"]!.GetValue<string>());continue;}
                var name = digest < 0 ? reference : reference[..digest]; var colon = name.LastIndexOf(':');
                Console.WriteLine(JsonSerializer.Serialize(new { ID = row["id"]!.GetValue<string>(), Repository = colon < 0 ? name : name[..colon], Tag = colon < 0 ? "<none>" : name[(colon + 1)..], Digest = digest < 0 ? "<none>" : reference[(digest + 1)..],
                    Size = row["listedSize"]?.GetValue<string>() ?? (row["size"]?.GetValue<long>() ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture) + "B" }));
            }
            return 0;
        }
        if (args[2] == "image" && args[3] == "inspect")
        {
            if(args[^1].Contains(".Metadata",StringComparison.Ordinal))
            {
                if(state["metadataWait"] is {} marker)
                {var name=marker.GetValue<string>();await File.WriteAllTextAsync(name+".tmp",Environment.ProcessId.ToString());File.Move(name+".tmp",name);await Task.Delay(Timeout.Infinite);}
                foreach(var reference in args.Skip(4).TakeWhile(value=>value!="--format"))
                {
                    var inspected=Find(reference);if(inspected is null)return 4;
                    if(args[^1].Contains(".RepoTags",StringComparison.Ordinal))
                    {
                        if(state["metadataFailId"]?.GetValue<string>()==reference)return 9;
                        var tags=inspected["metadataTags"]?.AsArray().Select(value=>value!.GetValue<string>()).ToArray()
                            ??images.Where(row=>row!["id"]!.GetValue<string>()==reference)
                                .Select(row=>row!["reference"]!.GetValue<string>()).Where(value=>!value.StartsWith("sha256:",StringComparison.Ordinal)&&!value.Contains('@')).ToArray();
                        Console.WriteLine(JsonSerializer.Serialize(new{Id=inspected["id"]!.GetValue<string>(),Size=inspected["size"]!.GetValue<long>(),
                            Created="2026-11-29T10:00:00Z",Metadata=new{LastTagTime="2026-11-29T11:00:00Z"},RepoTags=tags,RepoDigests=Array.Empty<string>(),
                            Config=new{Labels=new Dictionary<string,string?>{["v8-ci.project"]=inspected["labels"]?["v8-ci.project"]?.GetValue<string>()}}}));
                        continue;
                    }
                    Console.WriteLine(JsonSerializer.Serialize(new{Id=inspected["id"]!.GetValue<string>(),Size=inspected["size"]!.GetValue<long>(),Created="2026-11-29T10:00:00Z",
                        Metadata=new{LastTagTime="2026-11-29T11:00:00Z"},Labels=inspected["labels"],RepoDigests=Array.Empty<string>()}));
                }
                return 0;
            }
            if (args[4] == target && scenario == "promotion-inspect" && state["targetWasPromoted"]?.GetValue<bool>() == true && state["targetInspectFailed"]?.GetValue<bool>() != true)
            { state["targetInspectFailed"] = true; await Save(); return 9; }
            var row = Find(args[4]); if (row is null) return 4;
            if(args[6]=="{{index .Config.Labels \"v8-ci.build-operation\"}}")Console.WriteLine(row["labels"]?["v8-ci.build-operation"]?.GetValue<string>()??"");
            else if (args[6] == "{{if .RepoTags}}{{len .RepoTags}}{{else}}0{{end}}") Console.WriteLine(images.Count(item => item!["id"]!.GetValue<string>() == row["id"]!.GetValue<string>()));
            else if (args[6] == "{{json .Id}}") Console.WriteLine(JsonSerializer.Serialize(row["id"]!.GetValue<string>()));
            else if (args[6].Contains(".Architecture", StringComparison.Ordinal)) Console.WriteLine(JsonSerializer.Serialize(new { Id = row["id"]!.GetValue<string>(), Os = "linux", Architecture = "amd64", Labels = row["labels"] }));
            else Console.WriteLine(JsonSerializer.Serialize(new { Id = row["id"]!.GetValue<string>(), Size = row["size"]!.GetValue<long>() }));
            return 0;
        }
        if(args[2]=="ps"){if(state["imageContainer"]?.GetValue<bool>()==true)Console.WriteLine("fixture-container");return 0;}
        if (args[2] == "image" && args[3] == "tag")
        {
            var row = Find(args[4]); if (row is null) return 4; Tag(row, args[5]);
            if (args[5] == target && args[4] == candidateId) state["targetWasPromoted"] = true;
            await Save(); return 0;
        }
        if (args[2] == "image" && args[3] == "pull")
        {
            var row = state["pullImages"]?.AsArray().FirstOrDefault(row => row!["reference"]!.GetValue<string>() == args[4]);
            if (row is null) return 4;
            Tag(row, args[4]); store[row["id"]!.GetValue<string>()] = row.DeepClone(); await Save(); return 0;
        }
        if (args[2] == "image" && args[3] == "rm")
        {
            if(args[4]=="--no-prune")args=[..args.Take(4),..args.Skip(5),"--no-prune"];
            if(state["temporaryCleanupFailure"]?.GetValue<bool>()==true&&args.Contains("--no-prune")&&args.Any(value=>value.StartsWith("v8-ci-current-pc:",StringComparison.Ordinal)))return 9;
            if (scenario == "delete-failure") return 9;
            if (scenario == "cleanup" && args[4].StartsWith("v8-ci-component-build:", StringComparison.Ordinal)) return 9;
            var row = images.FirstOrDefault(row => row!["reference"]!.GetValue<string>() == args[4]);
            if (row is null)
            {
                if (store[args[4]] is null) return 4;
                if (state["imageContainer"]?.GetValue<bool>() == true || images.Any(item => item!["id"]!.GetValue<string>() == args[4])) return 1;
                store.Remove(args[4]); await Save();
                Console.WriteLine("Deleted: " + args[4]);
                return 0;
            }
            var removedId=row!["id"]!.GetValue<string>();images.Remove(row);
            var fullyRemoved = !images.Any(item=>item!["id"]!.GetValue<string>()==removedId);
            if (fullyRemoved) store.Remove(removedId);
            await Save();
            Console.WriteLine("Untagged: "+args[4]);
            if(fullyRemoved)Console.WriteLine("Deleted: "+removedId);
            return 0;
        }
        if (args[2] == "build")
        {
            if (scenario == "build-failure")
            { Console.Error.WriteLine("ERROR: failed to build: failed to solve: rust:1.98: failed to fetch oauth token: auth.docker.io"); return 1; }
            if (state["buildWait"] is { } marker)
            { await File.WriteAllTextAsync(marker.GetValue<string>(), "started"); await Task.Delay(Timeout.Infinite); }
            var reference = args[Array.IndexOf(args, "--tag") + 1];
            var row = new JsonObject { ["reference"] = reference, ["id"] = candidateId, ["size"] = 456L, ["labels"] = new JsonObject() };
            if(reference.StartsWith("v8-ci-current-pc:",StringComparison.Ordinal))row["labels"]!["v8-ci.build-operation"]=reference["v8-ci-current-pc:".Length..];
            Tag(row, reference); store[candidateId] = row.DeepClone(); await Save();
            await File.WriteAllTextAsync(args[Array.IndexOf(args, "--iidfile") + 1], candidateId + "\n");
            Console.WriteLine("candidate-built"); return 0;
        }
        if (args[2] == "run")
        {
            if (scenario == "layout") return 8;
            if (scenario == "external-target" && args.Contains(candidateId))
            {
                var row = Find(target)!.DeepClone(); row["id"] = "sha256:" + new string('e', 64);
                store[row["id"]!.GetValue<string>()] = row.DeepClone(); Tag(row, target); await Save();
            }
            Console.WriteLine("runtime-checked"); return 0;
        }
        return 3;
    }
}
