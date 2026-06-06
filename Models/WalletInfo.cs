namespace MoneroMining.Models;

/// <summary>
/// Represents the current state of a Monero wallet connected via monero-wallet-rpc.
/// </summary>
public class WalletInfo
{
    /// <summary>Primary wallet address (used for mining rewards).</summary>
    public string Address { get; set; } = "";

    /// <summary>Total balance in atomic units (1 XMR = 1e12 atomic units).</summary>
    public ulong Balance { get; set; }

    /// <summary>Unlocked (spendable) balance in atomic units.</summary>
    public ulong UnlockedBalance { get; set; }

    /// <summary>Balance in XMR (human-readable).</summary>
    public double BalanceXmr => Balance / 1_000_000_000_000.0;

    /// <summary>Unlocked balance in XMR (human-readable).</summary>
    public double UnlockedBalanceXmr => UnlockedBalance / 1_000_000_000_000.0;

    /// <summary>Whether the wallet is open and connected.</summary>
    public bool IsOpen { get; set; }

    /// <summary>Current block height of the wallet's sync state.</summary>
    public ulong BlockHeight { get; set; }

    /// <summary>Whether the wallet is fully synced.</summary>
    public bool IsSynced { get; set; }

    /// <summary>Whether the wallet is connected to a daemon.</summary>
    public bool IsConnected { get; set; }

    /// <summary>Wallet file name (without path).</summary>
    public string WalletName { get; set; } = "";

    /// <summary>Formatted balance display string.</summary>
    public string BalanceDisplay => $"{BalanceXmr:F6} XMR";

    /// <summary>Formatted unlocked balance display string.</summary>
    public string UnlockedBalanceDisplay => $"{UnlockedBalanceXmr:F6} XMR";
}