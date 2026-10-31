using Microsoft.EntityFrameworkCore;
using TaskTracker.Models;

namespace TaskTracker.Data;

public class TaskTrackerDbContext : DbContext
{
    public TaskTrackerDbContext(
        DbContextOptions<TaskTrackerDbContext> options)
        : base(options)
    {
    }

    public DbSet<TaskItem> Tasks => Set<TaskItem>();
}