
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaskTracker.Contracts;
using TaskTracker.Data;
using TaskTracker.Messaging;
using TaskTracker.Models;

namespace TaskTracker.Controllers;

[ApiController]
[Route("api/[controller]")]
public class TasksController : ControllerBase
{
    private readonly TaskTrackerDbContext _db;
    private readonly TaskCreatedPublisher _publisher;
    private readonly ILogger<TasksController> _logger;

    public TasksController(
        TaskTrackerDbContext db,
        TaskCreatedPublisher publisher,
        ILogger<TasksController> logger)
    {
        _db = db;
        _publisher = publisher;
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

        var notification = new TaskCreatedNotification(
            task.Id,
            task.Title,
            task.CreatedAtUtc);

        try
        {
            await _publisher.PublishTaskCreatedAsync(
                notification,
                HttpContext.RequestAborted);
        }
        catch (Exception exception)
        {
            // The task is already saved. Log the publishing failure
            // rather than pretending that the database operation failed.
            _logger.LogError(
                exception,
                "Task {TaskId} was created, but its event could not be published.",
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
