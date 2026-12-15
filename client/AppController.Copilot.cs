using System.Text.Json;

namespace VoiceBridge.Client;

internal sealed partial class AppController
{
    private const string CopilotPath = "/api/v1/copilot";
    private const string MemoryPath = "/api/v1/memory";

    private async Task ReadCopilotStatusAsync()
    {
        var requested = config;
        var data = await bridge.GetJsonAsync(requested, CopilotPath + "/status", stopping.Token);
        if (IsCurrentServer(requested)) Emit("copilot_status", data, false);
    }

    private async Task ReadCopilotContactAsync(ClientConfig requested, int contactId, CancellationToken token)
    {
        if (contactId < 1) throw new ArgumentException("请选择有效的记忆库联系人。");
        var data = await bridge.GetJsonAsync(requested, $"{CopilotPath}/contacts/{contactId}", token);
        if (IsCurrentServer(requested) && !token.IsCancellationRequested) Emit("copilot_contact", data, false);
    }

    private async Task TestCopilotAsync()
    {
        var requested = config;
        try
        {
            var data = await bridge.PostJsonAsync(requested, CopilotPath + "/test", new { }, stopping.Token);
            if (IsCurrentServer(requested)) Emit("copilot_test_result", data, false);
        }
        catch (Exception error)
        {
            if (IsCurrentServer(requested))
                Emit("copilot_test_result", new { ok = false, error = error.Message }, false);
        }
    }

    private static int MemoryId(int? id) => id is > 0
        ? id.Value
        : throw new ArgumentException("请选择有效的记忆库条目。");

    private async Task MutateMemoryAsync(string command, JsonElement payload)
    {
        var requested = config;
        var token = stopping.Token;
        var contactId = payload.Int("contact_id");
        var contactsPath = MemoryPath + "/contacts";
        var glossaryPath = MemoryPath + "/glossary";
        switch (command)
        {
            case "save_memory_contact":
                contactId ??= payload.Int("id");
                if (contactId is null)
                    await bridge.PostJsonAsync(requested, contactsPath, payload, token);
                else
                    await bridge.PutJsonAsync(requested, $"{contactsPath}/{MemoryId(contactId)}", payload, token);
                break;
            case "delete_memory_contact":
                await bridge.DeleteAsync(requested, $"{contactsPath}/{MemoryId(contactId ?? payload.Int("id"))}", token);
                contactId = null;
                break;
            case "add_memory_loop":
                await bridge.PostJsonAsync(requested, $"{contactsPath}/{MemoryId(contactId)}/loops", payload, token);
                break;
            case "toggle_memory_loop":
                var loopId = MemoryId(payload.Int("loop_id") ?? payload.Int("id"));
                var status = payload.String("status");
                if (status is null && payload.Bool("done") is bool done)
                    status = done ? "done" : "open";
                var loop = await bridge.PatchJsonAsync(requested, $"{MemoryPath}/loops/{loopId}", new { status }, token);
                contactId = loop.Int("contact_id");
                break;
            case "delete_memory_loop":
                await bridge.DeleteAsync(requested,
                    $"{MemoryPath}/loops/{MemoryId(payload.Int("loop_id") ?? payload.Int("id"))}", token);
                break;
            case "add_glossary_term":
                // The contact ID for a global mapping can still identify the editor to refresh.
                var body = new
                {
                    scope = payload.String("scope") ?? "global",
                    contact_id = payload.String("scope") == "contact" ? contactId : null,
                    source_term = payload.String("source_term"),
                    target_term = payload.String("target_term"),
                    avoid_term = payload.String("avoid_term") ?? "",
                    notes = payload.String("notes") ?? ""
                };
                await bridge.PostJsonAsync(requested, glossaryPath, body, token);
                break;
            case "delete_glossary_term":
                await bridge.DeleteAsync(requested,
                    $"{glossaryPath}/{MemoryId(payload.Int("term_id") ?? payload.Int("id"))}", token);
                break;
        }

        if (!IsCurrentServer(requested) || token.IsCancellationRequested) return;
        var data = await bridge.GetJsonAsync(requested, CopilotPath + "/status", token);
        if (!IsCurrentServer(requested) || token.IsCancellationRequested) return;
        Emit("copilot_status", data, false);
        var selected = data.Property("contact").Int("id");
        var contacts = data.Property("contacts");
        if (contactId is null && selected is null && contacts.ValueKind == JsonValueKind.Array && contacts.GetArrayLength() > 0)
            contactId = contacts[0].Int("id");
        if (contactId is int id && id != selected)
            await ReadCopilotContactAsync(requested, id, token);
        else
            Emit("copilot_contact", data, false);
        if (IsCurrentServer(requested) && !token.IsCancellationRequested)
            Toast("success", "记忆库已更新。");
    }
}
