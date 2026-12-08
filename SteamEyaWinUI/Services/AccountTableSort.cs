using SteamEyaWinUI.Models;

namespace SteamEyaWinUI.Services;

internal static class AccountTableSortFields
{
    public const string Default = "default";
    public const string Account = "account";
    public const string Name = "name";
    public const string Status = "status";

    public static string Normalize(string? value) => value switch
    {
        Default => Default,
        Name => Name,
        Status => Status,
        Account => Account,
        _ => Default
    };
}

internal static class AccountTableSortDirections
{
    public const string Ascending = "ascending";
    public const string Descending = "descending";

    public static string Normalize(string? value) =>
        string.Equals(value, Descending, StringComparison.OrdinalIgnoreCase)
            ? Descending
            : Ascending;
}

internal static class AccountTableSecondarySortFields
{
    public const string Default = "default";
    public const string Playtime = "playtime";

    public static string Normalize(string? value) =>
        string.Equals(value, Playtime, StringComparison.OrdinalIgnoreCase)
            ? Playtime
            : Default;
}

/// <summary>
/// 账号管理表和账号查询表共用的排序规则。
/// default 保持账号库加载时的原顺序，也就是加入排序设置前的默认查询顺序。
/// 状态排序：可用 → 冷却中（按剩余时间从短到长）→ 状态未知 → VAC。
/// 二级排序默认不启用；启用游戏时间后，作为一级排序相同值之间的次级排序键。
/// </summary>
internal static class AccountTableSort
{
    private static readonly StringComparer TextComparer = StringComparer.CurrentCultureIgnoreCase;

    public static IOrderedEnumerable<SteamAccountHistoryItem> Apply(
        IEnumerable<SteamAccountHistoryItem> accounts,
        string? field,
        string? direction,
        string? secondaryField)
    {
        var descending = string.Equals(
            AccountTableSortDirections.Normalize(direction),
            AccountTableSortDirections.Descending,
            StringComparison.Ordinal);

        var primaryField = AccountTableSortFields.Normalize(field);
        var ordered = primaryField switch
        {
            AccountTableSortFields.Name => OrderByName(accounts, descending),
            AccountTableSortFields.Status => OrderByStatus(accounts, descending),
            AccountTableSortFields.Account => descending
                ? accounts.OrderByDescending(account => account.AccountName, TextComparer)
                : accounts.OrderBy(account => account.AccountName, TextComparer),
            _ => accounts.OrderBy(_ => 0)
        };

        return ApplySecondaryAndTieBreaker(
            ordered,
            primaryField,
            AccountTableSecondarySortFields.Normalize(secondaryField),
            descending);
    }

    private static IOrderedEnumerable<SteamAccountHistoryItem> OrderByName(
        IEnumerable<SteamAccountHistoryItem> accounts,
        bool descending)
    {
        // 没有名称的账号始终排在已同步名称之后，避免倒序时把空值顶到最上面。
        var namedFirst = accounts.OrderBy(account =>
            string.IsNullOrWhiteSpace(account.PersonaName) ? 1 : 0);
        return descending
            ? namedFirst
                .ThenByDescending(account => account.PersonaName?.Trim() ?? string.Empty, TextComparer)
            : namedFirst
                .ThenBy(account => account.PersonaName?.Trim() ?? string.Empty, TextComparer);
    }

    private static IOrderedEnumerable<SteamAccountHistoryItem> OrderByStatus(
        IEnumerable<SteamAccountHistoryItem> accounts,
        bool descending)
    {
        return descending
            ? accounts.OrderByDescending(GetStatusSortKey)
            : accounts.OrderBy(GetStatusSortKey);
    }

    private static IOrderedEnumerable<SteamAccountHistoryItem> ApplySecondaryAndTieBreaker(
        IOrderedEnumerable<SteamAccountHistoryItem> ordered,
        string primaryField,
        string secondaryField,
        bool descending)
    {
        if (string.Equals(
                secondaryField,
                AccountTableSecondarySortFields.Playtime,
                StringComparison.Ordinal))
        {
            // 游戏时间显示为“-”的账号始终排在最前；有值时按当前排序方向比较小时数。
            ordered = ordered
                .ThenBy(account => HasDisplayedPlaytime(account) ? 1 : 0);
            ordered = descending
                ? ordered.ThenByDescending(GetPlaytimeSortValue)
                : ordered.ThenBy(GetPlaytimeSortValue);
        }

        // 默认一级且未启用二级时保持账号库原顺序；其余情况补稳定的账号名兜底。
        if (string.Equals(primaryField, AccountTableSortFields.Default, StringComparison.Ordinal) &&
            !string.Equals(
                secondaryField,
                AccountTableSecondarySortFields.Playtime,
                StringComparison.Ordinal))
        {
            return ordered;
        }

        return descending
            ? ordered.ThenByDescending(account => account.AccountName, TextComparer)
            : ordered.ThenBy(account => account.AccountName, TextComparer);
    }

    private static bool HasDisplayedPlaytime(SteamAccountHistoryItem account) =>
        account.Cs2PlaytimeHours is { } hours && double.IsFinite(hours);

    private static double GetPlaytimeSortValue(SteamAccountHistoryItem account) =>
        HasDisplayedPlaytime(account) ? account.Cs2PlaytimeHours!.Value : 0;

    private static StatusSortKey GetStatusSortKey(SteamAccountHistoryItem account)
    {
        if (account.GcVacBanned == true)
        {
            return new StatusSortKey(3, uint.MaxValue);
        }

        var remaining = account.RemainingCooldownSeconds;
        if (!remaining.HasValue || remaining.Value == 0)
        {
            return new StatusSortKey(0, 0);
        }

        if (remaining.Value > int.MaxValue)
        {
            return new StatusSortKey(2, uint.MaxValue);
        }

        return new StatusSortKey(1, remaining.Value);
    }

    private readonly record struct StatusSortKey(int Rank, uint Seconds) : IComparable<StatusSortKey>
    {
        public int CompareTo(StatusSortKey other)
        {
            var rank = Rank.CompareTo(other.Rank);
            return rank != 0 ? rank : Seconds.CompareTo(other.Seconds);
        }
    }
}
