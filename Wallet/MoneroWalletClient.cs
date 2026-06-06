using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MoneroMining.Models;

namespace MoneroMining.Wallet;

/// <summary>
/// JSON-RPC client for interacting with monero-wallet-rpc.
/// Provides balance queries, address retrieval, and sync status for the mining UI.
/// </summary>
public class MoneroWalletClient : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly string _walletRpcUrl;
    private bool _disposed;

    public MoneroWalletClient(string walletRpcUrl = "http://127.0.0.1:18082",
                               string? username = null, string? password = null)
    {
        _walletRpcUrl = walletRpcUrl;

        var handler = new HttpClientHandler();
        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30),
            BaseAddress = new Uri(walletRpcUrl)
        };
        _httpClient.DefaultRequestHeaders.Add("Accept", "application/json");

        if (!string.IsNullOrWhiteSpace(username))
        {
            var byteArray = Encoding.ASCII.GetBytes($"{username}:{password ?? ""}");
            _httpClient.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue(
                    "Basic", Convert.ToBase64String(byteArray));
        }
    }

    /// <summary>
    /// Gets the wallet balance (total + unlocked).
    /// </summary>
    public async Task<WalletInfo?> GetWalletInfoAsync()
    {
        try
        {
            var balanceResult = await SendRpcRequestAsync("get_balance");
            var addressResult = await SendRpcRequestAsync("get_address");
            var heightResult = await SendRpcRequestAsync("get_height");

            if (balanceResult == null || addressResult == null || heightResult == null)
                return null;

            var balance = balanceResult.RootElement.TryGetProperty("result", out var balResult)
                ? balResult : default;
            var address = addressResult.RootElement.TryGetProperty("result", out var addrResult)
                ? addrResult : default;
            var height = heightResult.RootElement.TryGetProperty("result", out var hResult)
                ? hResult : default;

            var info = new WalletInfo
            {
                Balance = balance.TryGetProperty("balance", out var b) ? b.GetUInt64() : 0,
                UnlockedBalance = balance.TryGetProperty("unlocked_balance", out var ub) ? ub.GetUInt64() : 0,
                Address = address.TryGetProperty("address", out var a) ? a.GetString() ?? "" : "",
                BlockHeight = height.TryGetProperty("height", out var h) ? h.GetUInt64() : 0,
                IsOpen = true,
                IsConnected = true,
                IsSynced = address.TryGetProperty("address", out _)
            };

            return info;
        }
        catch
        {
            return new WalletInfo { IsOpen = false, IsConnected = false };
        }
    }

    /// <summary>
    /// Gets only the wallet address (for populating the mining wallet field).
    /// </summary>
    public async Task<string?> GetWalletAddressAsync()
    {
        try
        {
            var result = await SendRpcRequestAsync("get_address");
            if (result == null) return null;
            var address = result.RootElement.TryGetProperty("result", out var r)
                && r.TryGetProperty("address", out var a) ? a.GetString() : null;
            return address;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Checks if the wallet RPC is reachable.
    /// </summary>
    public async Task<bool> IsWalletAvailableAsync()
    {
        try
        {
            var result = await SendRpcRequestAsync("get_height");
            return result != null;
        }
        catch
        {
            return false;
        }
    }

    private async Task<JsonDocument?> SendRpcRequestAsync(string method, object? @params = null)
    {
        var request = new
        {
            jsonrpc = "2.0",
            id = Guid.NewGuid().ToString(),
            method,
            @params
        };

        var json = JsonSerializer.Serialize(request);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        var response = await _httpClient.PostAsync("/json_rpc", content);
        response.EnsureSuccessStatusCode();

        var responseBody = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(responseBody);
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _httpClient.Dispose();
            _disposed = true;
        }
    }
}