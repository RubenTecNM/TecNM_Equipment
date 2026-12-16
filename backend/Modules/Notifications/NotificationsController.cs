using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TecnmInventario.Api.Common.Pagination;
using TecnmInventario.Api.Modules.Notifications;

namespace TecnmInventario.Api.Modules.Notifications;

[ApiController]
[Route("api/[controller]")]
public class NotificationsController : ControllerBase
{
    private readonly NotificationsService _service;

    public NotificationsController(NotificationsService service)
    {
        _service = service;
    }

    [HttpGet]
    [Authorize(Policy = "notifications.use")]
    public async Task<ActionResult<GetNotificationsResponse>> GetNotifications(
        [FromQuery] PagedRequest pagination,
        [FromQuery] string? type,
        [FromQuery] bool? unread,
        CancellationToken cancellationToken)
    {
        var query = new GetNotificationsQuery(type, unread, pagination.PageNumber, pagination.PageSize);
        return Ok(await _service.GetNotificationsAsync(query, cancellationToken));
    }

    [HttpGet("unread-count")]
    [Authorize(Policy = "notifications.use")]
    public async Task<ActionResult<UnreadCountResponse>> GetUnreadCount(CancellationToken cancellationToken)
    {
        return Ok(await _service.GetUnreadCountAsync(new GetUnreadCountQuery(), cancellationToken));
    }

    [HttpPost("{notificationId:long}/read")]
    [Authorize(Policy = "notifications.use")]
    public async Task<IActionResult> MarkRead(long notificationId, CancellationToken cancellationToken)
    {
        var found = await _service.MarkReadAsync(new MarkNotificationReadCommand(notificationId), cancellationToken);
        return found ? NoContent() : NotFound();
    }

    [HttpPost("read-all")]
    [Authorize(Policy = "notifications.use")]
    public async Task<ActionResult<ReadAllResponse>> ReadAll(
        [FromQuery] string? type,
        CancellationToken cancellationToken)
    {
        return Ok(await _service.ReadAllAsync(new ReadAllNotificationsCommand(type), cancellationToken));
    }
}
