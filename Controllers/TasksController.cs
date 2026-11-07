using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaskTracker.Contracts;
using TaskTracker.Data;
using TaskTracker.Models;
using TaskTracker.Services;

namespace TaskTracker.Controllers;

[ApiController]
[Route("api/[controller]")]
public class TasksController : ControllerBase
{
    private readonly TaskTrackerDbContext _db;
    private readonly NotificationClient _notificationClient;
    private readonly ILogger<TasksController> _logger;

    public TasksController(
        TaskTrackerDbContext db,
        NotificationClient notificationClient,
        ILogger<TasksController> logger)
    {
        _db = db;
        _notificationClient = notificationClient;
        _logger = logger;
    }

    // GET /api/tasks
    [HttpGet]
    public async Task<ActionResult<List<TaskItem>>> GetAll()
    {
        var tasks = await _db.Tasks
            .AsNoTracking()
            .OrderByDescending(t => t.CreatedAtUtc)
            .ToListAsync();

        return Ok(tasks);
    }

    // GET /api/tasks/1
    [HttpGet("{id:int}")]
    public async Task<ActionResult<TaskItem>> GetById(int id)
    {
        var task = await _db.Tasks.FindAsync(id);

        if (task is null)
            return NotFound();

        return Ok(task);
    }

    // POST /api/tasks
    [HttpPost]
    public async Task<ActionResult<TaskItem>> Create(
        CreateTaskRequest request)
    {
        var task = new TaskItem
        {
            Title = request.Title,
            Description = request.Description
        };

        _db.Tasks.Add(task);

        await _db.SaveChangesAsync();

        // Notify the notification service after saving the task.
        var notification = new TaskCreatedNotification(
            task.Id,
            task.Title,
            task.CreatedAtUtc);

        try
        {
            await _notificationClient.SendTaskCreatedAsync(
                notification,
                HttpContext.RequestAborted);
        }
        catch (HttpRequestException exception)
        {
            _logger.LogWarning(
                exception,
                "Task {TaskId} was created, but notification delivery failed.",
                task.Id);
        }
        catch (OperationCanceledException)
            when (!HttpContext.RequestAborted.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Notification request timed out for task {TaskId}.",
                task.Id);
        }

        return CreatedAtAction(
            nameof(GetById),
            new { id = task.Id },
            task);
    }

    // PUT /api/tasks/1
    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update(
        int id,
        UpdateTaskRequest request)
    {
        var task = await _db.Tasks.FindAsync(id);

        if (task is null)
            return NotFound();

        task.Title = request.Title;
        task.Description = request.Description;
        task.IsCompleted = request.IsCompleted;

        await _db.SaveChangesAsync();

        return NoContent();
    }

    // DELETE /api/tasks/1
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id)
    {
        var task = await _db.Tasks.FindAsync(id);

        if (task is null)
            return NotFound();

        _db.Tasks.Remove(task);

        await _db.SaveChangesAsync();

        return NoContent();
    }
}