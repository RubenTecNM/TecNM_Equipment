namespace TecnmInventario.Api.Modules.Notifications;

public sealed record GetNotificationsQuery(
    string? Type,
    bool? Unread,
    int PageNumber = 1,
    int PageSize = 20);

public sealed record NotificationItem(
    long Id,
    string Type,
    string Title,
    string? Body,
    string? Link,
    DateTime CreatedAt,
    DateTime? ReadAt);

public sealed record NotificationGroup(string Type, int Unread);

public sealed record GetNotificationsResponse(
    IReadOnlyList<NotificationItem> Items,
    int PageNumber,
    int PageSize,
    int TotalCount,
    IReadOnlyList<NotificationGroup> Groups);

public sealed record GetUnreadCountQuery();

public sealed record UnreadCountResponse(int Unread);

public sealed record MarkNotificationReadCommand(long NotificationId);

public sealed record ReadAllNotificationsCommand(string? Type);

public sealed record ReadAllResponse(int Marked);
