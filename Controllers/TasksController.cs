
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaskTracker.Contracts;
using TaskTracker.Data;
using TaskTracker.Models;
using System.Text.Json;
using System.Diagnostics;
using TaskTracker.Outbox;

namespace TaskTracker.Controllers;

[ApiController]
[Route("api/[controller]")]
public class TasksController : ControllerBase
{
    private readonly TaskTrackerDbContext _db;

    public TasksController(
        TaskTrackerDbContext db)
    {
        _db = db;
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
        CreateTaskRequest request,
        CancellationToken cancellationToken)
    {
        await using var transaction =
            await _db.Database.BeginTransactionAsync(cancellationToken);

        var task = new TaskItem
        {
            Title = request.Title,
            Description = request.Description
        };

        _db.Tasks.Add(task);

        // Save first so PostgreSQL generates the Task ID.
        // The transaction is still open, so this is not committed yet.
        await _db.SaveChangesAsync(cancellationToken);

        var notification = new TaskCreatedNotification(
            task.Id,
            task.Title,
            task.CreatedAtUtc);

        var outboxMessage = new OutboxMessage
        {
            Id = Guid.NewGuid(),
            Type = "TaskCreated",
            Payload = JsonSerializer.Serialize(notification),
            OccurredAtUtc = DateTime.UtcNow,
            CorrelationId = HttpContext.TraceIdentifier,
            TraceParent = Activity.Current?.Id,
            TraceState = Activity.Current?.TraceStateString
        };

        _db.OutboxMessages.Add(outboxMessage);

        await _db.SaveChangesAsync(cancellationToken);

        // Task and OutboxMessage become durable together.
        await transaction.CommitAsync(cancellationToken);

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
