using System.Security.Cryptography;
using System.Text.Json;

namespace FSM3;

internal sealed class SavedAccount
{
    public required string Uuid { get; init; }
    public required string Player { get; init; }
    public required string ClientId { get; init; }
    public required string Refresh { get; init; }
    public string Skin { get; init; } = "";
    public override string ToString() => Player;
}

internal sealed class Vault(IReadOnlyList<string> directories)
{
    private readonly UserFile file = new(directories, "accounts.dat");
    internal bool ReadFailed { get; private set; }
    private sealed class State
    {
        public List<SavedAccount> Accounts { get; set; } = [];
        public string CurseKey { get; set; } = "";
    }
    private State state = new();
    internal IReadOnlyList<SavedAccount> Accounts => state.Accounts;
    private static readonly Lazy<string> DistributionKey = new(() =>
    {
        using var stream = typeof(Vault).Assembly.GetManifestResourceStream("FSM3.Distribution");
        if (stream == null) return "";
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim();
    });
    internal string CurseKey => DistributionKey.Value.Length > 0 ? DistributionKey.Value : state.CurseKey;

    internal void Load()
    {
        ReadFailed = false;
        state = file.Read(path =>
        {
            byte[] raw = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            try
            {
                var saved = JsonSerializer.Deserialize<State>(raw);
                if (saved?.Accounts == null || saved.Accounts.Any(a => a == null || string.IsNullOrEmpty(a.Player)
                    || string.IsNullOrEmpty(a.Uuid) || string.IsNullOrEmpty(a.Refresh) || string.IsNullOrEmpty(a.ClientId)))
                    throw new InvalidDataException("无法读取本机账号。");
                saved.CurseKey ??= "";
                return saved;
            }
            finally { CryptographicOperations.ZeroMemory(raw); }
        }, _ => ReadFailed = true) ?? new State();
    }

    private void Save()
    {
        byte[] raw = JsonSerializer.SerializeToUtf8Bytes(state);
        try { file.Write(ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    public void Put(MicrosoftLogin result)
    {
        var session = result.Session;
        state.Accounts.RemoveAll(a => a.Uuid == session.Uuid);
        state.Accounts.Insert(0, new()
        {
            Player = session.Name, Uuid = session.Uuid, Refresh = result.Refresh,
            ClientId = session.ClientId, Skin = session.SkinUrl
        });
        Save();
    }

    public void Remove(string uuid)
    {
        var before = state.Accounts.ToList();
        state.Accounts.RemoveAll(a => a.Uuid == uuid);
        try { Save(); }
        catch { state.Accounts = before; throw; }
    }
}
