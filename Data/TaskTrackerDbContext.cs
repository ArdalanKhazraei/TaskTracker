using Microsoft.EntityFrameworkCore;
using TaskTracker.Models;
using TaskTracker.Outbox;

namespace TaskTracker.Data;

public class TaskTrackerDbContext : DbContext
{
    public TaskTrackerDbContext(
        DbContextOptions<TaskTrackerDbContext> options)
        : base(options)
    {
    }

    public DbSet<TaskItem> Tasks => Set<TaskItem>();

    public DbSet<OutboxMessage> OutboxMessages =>
        Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<OutboxMessage>(entity =>
        {
            entity.HasKey(message => message.Id);

            entity.Property(message => message.Type)
                .HasMaxLength(200)
                .IsRequired();

            entity.Property(message => message.Payload)
                .IsRequired();

            entity.Property(message => message.OccurredAtUtc)
                .IsRequired();
            
            entity.Property(message => message.CorrelationId)
                .HasMaxLength(128);

            entity.Property(message => message.TraceParent)
                .HasMaxLength(256);

            entity.Property(message => message.TraceState)
                .HasMaxLength(512);

            entity.HasIndex(message => new
            {
                message.ProcessedAtUtc,
                message.OccurredAtUtc
            });
        });
    }
}