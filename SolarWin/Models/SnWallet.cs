using System.Text.Json;
using System.Text.Json.Serialization;
using SolarWin.Helpers;

namespace SolarWin.Models;

public sealed class SnWallet
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("pockets")]
    public List<SnWalletPocket> Pockets { get; set; } = [];

    [JsonPropertyName("account_id")]
    public Guid? AccountId { get; set; }

    [JsonPropertyName("realm_id")]
    public Guid? RealmId { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("is_primary")]
    public bool IsPrimary { get; set; }

    [JsonPropertyName("public_id")]
    public string? PublicId { get; set; }

    [JsonPropertyName("account")]
    public SnAccount? Account { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; set; }

    [JsonPropertyName("deleted_at")]
    public DateTimeOffset? DeletedAt { get; set; }

    [JsonIgnore]
    public string PillTitle => string.IsNullOrWhiteSpace(Name) ? "余额" : Name.Trim();

    [JsonIgnore]
    public string DisplayName
    {
        get
        {
            var baseName = string.IsNullOrWhiteSpace(Name)
                ? $"钱包 {Id.ToString("N")[..8]}"
                : Name.Trim();
            if (RealmId is not null)
            {
                return $"{baseName}（领域）";
            }

            return IsPrimary ? $"{baseName}（默认）" : baseName;
        }
    }
}

public sealed class SnWalletPocket
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    [JsonPropertyName("held_amount")]
    public decimal HeldAmount { get; set; }

    [JsonPropertyName("wallet_id")]
    public Guid WalletId { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; set; }

    [JsonPropertyName("deleted_at")]
    public DateTimeOffset? DeletedAt { get; set; }

    [JsonIgnore]
    public decimal AvailableAmount => Amount - HeldAmount;

    [JsonIgnore]
    public string CurrencyShort => WalletFormatting.CurrencyShortName(Currency);

    [JsonIgnore]
    public string CurrencyGlyph => WalletFormatting.CurrencyGlyph(Currency);

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Currency)
        ? "未知币种"
        : $"{CurrencyShort} · {AvailableAmount:0.##}";
}

public sealed class SnWalletTransaction
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    [JsonPropertyName("remarks")]
    public string? Remarks { get; set; }

    [JsonPropertyName("type")]
    public int Type { get; set; }

    [JsonPropertyName("status")]
    public int Status { get; set; }

    [JsonPropertyName("is_frozen")]
    public bool IsFrozen { get; set; }

    [JsonPropertyName("require_confirmation")]
    public bool RequireConfirmation { get; set; }

    [JsonPropertyName("frozen_at")]
    public DateTimeOffset? FrozenAt { get; set; }

    [JsonPropertyName("expires_at")]
    public DateTimeOffset? ExpiresAt { get; set; }

    [JsonPropertyName("confirmed_at")]
    public DateTimeOffset? ConfirmedAt { get; set; }

    [JsonPropertyName("payer_wallet_id")]
    public Guid? PayerWalletId { get; set; }

    [JsonPropertyName("payer_wallet")]
    public SnWallet? PayerWallet { get; set; }

    [JsonPropertyName("payee_wallet_id")]
    public Guid? PayeeWalletId { get; set; }

    [JsonPropertyName("payee_wallet")]
    public SnWallet? PayeeWallet { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; set; }

    [JsonPropertyName("deleted_at")]
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class SnWalletStats
{
    [JsonPropertyName("period_begin")]
    public DateTimeOffset? PeriodBegin { get; set; }

    [JsonPropertyName("period_end")]
    public DateTimeOffset? PeriodEnd { get; set; }

    [JsonPropertyName("total_transactions")]
    public int TotalTransactions { get; set; }

    [JsonPropertyName("total_orders")]
    public int TotalOrders { get; set; }

    [JsonPropertyName("total_income")]
    public decimal TotalIncome { get; set; }

    [JsonPropertyName("total_outgoing")]
    public decimal TotalOutgoing { get; set; }

    [JsonPropertyName("sum")]
    public decimal Sum { get; set; }

    [JsonPropertyName("income_categories")]
    public Dictionary<string, decimal> IncomeCategories { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("outgoing_categories")]
    public Dictionary<string, decimal> OutgoingCategories { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class CreateWalletRequest
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("realm_id")]
    public Guid? RealmId { get; set; }
}

public sealed class WalletTransferRequest
{
    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    [JsonPropertyName("currency")]
    public required string Currency { get; set; }

    [JsonPropertyName("pin_code")]
    public string? PinCode { get; set; }

    [JsonPropertyName("transfer_request_id")]
    public Guid? TransferRequestId { get; set; }

    [JsonPropertyName("payer_wallet_id")]
    public Guid? PayerWalletId { get; set; }

    [JsonPropertyName("payee_wallet_id")]
    public Guid? PayeeWalletId { get; set; }

    [JsonPropertyName("payee_account_id")]
    public Guid? PayeeAccountId { get; set; }

    [JsonPropertyName("payee_public_id")]
    public string? PayeePublicId { get; set; }

    [JsonPropertyName("remark")]
    public string? Remark { get; set; }

    [JsonPropertyName("freeze")]
    public bool Freeze { get; set; }

    [JsonPropertyName("require_confirmation")]
    public bool RequireConfirmation { get; set; }
}

public sealed class WalletPinStatusResponse
{
    [JsonPropertyName("has_pin")]
    public bool HasPin { get; set; }

    [JsonPropertyName("validation_required")]
    public bool ValidationRequired { get; set; }
}

public sealed class SnWalletExchangeOption
{
    [JsonPropertyName("source_currency")]
    public string SourceCurrency { get; set; } = string.Empty;

    [JsonPropertyName("source_amount")]
    public decimal SourceAmount { get; set; }

    [JsonPropertyName("target_currency")]
    public string TargetCurrency { get; set; } = string.Empty;

    [JsonPropertyName("target_amount")]
    public decimal TargetAmount { get; set; }

    [JsonIgnore]
    public string SourceCurrencyShort => WalletFormatting.CurrencyShortName(SourceCurrency);

    [JsonIgnore]
    public string TargetCurrencyShort => WalletFormatting.CurrencyShortName(TargetCurrency);

    [JsonIgnore]
    public string RateDisplayText => $"{SourceAmount:0.###} {SourceCurrencyShort} → {TargetAmount:0.###} {TargetCurrencyShort}";

    [JsonIgnore]
    public string FormulaBadgeText => $"{SourceAmount:0.###} {SourceCurrencyShort} = {TargetAmount:0.###} {TargetCurrencyShort}";
}

public sealed class WalletExchangeRequest
{
    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    [JsonPropertyName("currency")]
    public required string Currency { get; set; }

    [JsonPropertyName("wallet_id")]
    public Guid? WalletId { get; set; }

    [JsonPropertyName("remark")]
    public string? Remark { get; set; }
}

public sealed class SnWalletExchangeResponse
{
    [JsonPropertyName("wallet_id")]
    public Guid WalletId { get; set; }

    [JsonPropertyName("source_currency")]
    public string SourceCurrency { get; set; } = string.Empty;

    [JsonPropertyName("source_amount")]
    public decimal SourceAmount { get; set; }

    [JsonPropertyName("target_currency")]
    public string TargetCurrency { get; set; } = string.Empty;

    [JsonPropertyName("target_amount")]
    public decimal TargetAmount { get; set; }

    [JsonPropertyName("debit_transaction")]
    public SnWalletTransaction? DebitTransaction { get; set; }

    [JsonPropertyName("credit_transaction")]
    public SnWalletTransaction? CreditTransaction { get; set; }
}

public sealed class CreateWalletTransferRequestBody
{
    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    [JsonPropertyName("currency")]
    public required string Currency { get; set; }

    [JsonPropertyName("wallet_id")]
    public Guid? WalletId { get; set; }

    [JsonPropertyName("remark")]
    public string? Remark { get; set; }

    [JsonPropertyName("expiration_hours")]
    public int ExpirationHours { get; set; } = 24;

    [JsonPropertyName("freeze")]
    public bool Freeze { get; set; }

    [JsonPropertyName("require_confirmation")]
    public bool RequireConfirmation { get; set; }
}

public sealed class WalletTransferRequestData
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("currency")]
    public string Currency { get; set; } = string.Empty;

    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    [JsonPropertyName("remark")]
    public string? Remark { get; set; }

    [JsonPropertyName("freeze")]
    public bool Freeze { get; set; }

    [JsonPropertyName("require_confirmation")]
    public bool RequireConfirmation { get; set; }

    [JsonPropertyName("expires_at")]
    public DateTimeOffset? ExpiresAt { get; set; }

    [JsonPropertyName("payee_wallet_id")]
    public Guid? PayeeWalletId { get; set; }

    [JsonPropertyName("payee_public_id")]
    public string? PayeePublicId { get; set; }

    [JsonPropertyName("transaction_id")]
    public Guid? TransactionId { get; set; }
}

public sealed class WalletFundContributeRequest
{
    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }
}

public sealed class SnWalletOrder
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    /// <summary>0 = 待支付, 1 = 付款成功, 2 = 已取消, 3 = 完成, 4 = 已过期.</summary>
    [JsonPropertyName("status")]
    public int Status { get; set; }

    [JsonPropertyName("currency")]
    public string Currency { get; set; } = string.Empty;

    [JsonPropertyName("remarks")]
    public string? Remarks { get; set; }

    [JsonPropertyName("app_identifier")]
    public string AppIdentifier { get; set; } = string.Empty;

    [JsonPropertyName("product_identifier")]
    public string? ProductIdentifier { get; set; }

    [JsonPropertyName("meta")]
    public Dictionary<string, JsonElement>? Meta { get; set; }

    [JsonPropertyName("app")]
    public SnWalletOrderApp? App { get; set; }

    [JsonPropertyName("developer")]
    public SnWalletOrderDeveloper? Developer { get; set; }

    [JsonPropertyName("items")]
    public List<SnWalletOrderItem> Items { get; set; } = [];

    [JsonPropertyName("is_system_app")]
    public bool IsSystemApp { get; set; }

    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    [JsonPropertyName("expired_at")]
    public DateTimeOffset? ExpiredAt { get; set; }

    [JsonPropertyName("payer_wallet_id")]
    public Guid? PayerWalletId { get; set; }

    [JsonPropertyName("payee_wallet_id")]
    public Guid? PayeeWalletId { get; set; }

    [JsonPropertyName("transaction_id")]
    public Guid? TransactionId { get; set; }

    [JsonPropertyName("issuer_app_id")]
    public Guid? IssuerAppId { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; set; }

    [JsonPropertyName("deleted_at")]
    public DateTimeOffset? DeletedAt { get; set; }

    [JsonIgnore]
    public DateTimeOffset? EffectiveExpiredAt
        => ExpiredAt is { Year: > 1 } valid ? valid : null;

    [JsonIgnore]
    public bool IsPayable
        => Status == 0 && (EffectiveExpiredAt is null || EffectiveExpiredAt.Value > DateTimeOffset.UtcNow);
}

public sealed class SnWalletOrderApp
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("slug")]
    public string? Slug { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }
}

public sealed class SnWalletOrderDeveloper
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("publisher_id")]
    public string? PublisherId { get; set; }

    [JsonPropertyName("publisher_name")]
    public string? PublisherName { get; set; }
}

public sealed class SnWalletOrderItem
{
    [JsonPropertyName("product_identifier")]
    public string ProductIdentifier { get; set; } = string.Empty;

    [JsonPropertyName("quantity")]
    public int Quantity { get; set; }

    [JsonPropertyName("unit_price")]
    public decimal UnitPrice { get; set; }

    [JsonPropertyName("currency")]
    public string Currency { get; set; } = string.Empty;
}

public sealed class PayWalletOrderRequest
{
    [JsonPropertyName("pin_code")]
    public string? PinCode { get; set; }

    [JsonPropertyName("payer_wallet_id")]
    public Guid? PayerWalletId { get; set; }
}

public sealed class SnWalletInvoice
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("reference")]
    public string Reference { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = "void";

    [JsonPropertyName("currency")]
    public string Currency { get; set; } = string.Empty;

    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("items")]
    public List<SnWalletInvoiceItem> Items { get; set; } = [];

    [JsonPropertyName("app_id")]
    public string? AppId { get; set; }

    [JsonPropertyName("app_identifier")]
    public string? AppIdentifier { get; set; }

    [JsonPropertyName("payer_wallet_id")]
    public Guid? PayerWalletId { get; set; }

    [JsonPropertyName("payee_wallet_id")]
    public Guid? PayeeWalletId { get; set; }

    [JsonPropertyName("transaction_id")]
    public Guid? TransactionId { get; set; }

    [JsonPropertyName("auto_charge")]
    public bool AutoCharge { get; set; }

    [JsonPropertyName("due_at")]
    public DateTimeOffset? DueAt { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; set; }

    [JsonPropertyName("payment_error")]
    public string? PaymentError { get; set; }

    [JsonIgnore]
    public bool IsOpen => string.Equals(Status, "open", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsOverdue => IsOpen && DueAt is { Year: > 1 } due && due < DateTimeOffset.UtcNow;

    [JsonIgnore]
    public string DisplayTitle
        => !string.IsNullOrWhiteSpace(Description)
            ? Description.Trim()
            : !string.IsNullOrWhiteSpace(Reference)
                ? Reference.Trim()
                : "账单";
}

public sealed class SnWalletInvoiceItem
{
    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }
}
