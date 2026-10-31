using System.ComponentModel.DataAnnotations;

namespace TaskTracker.Contracts;

public record UpdateTaskRequest(
    [Required]
    [MaxLength(200)]
    string Title,

    [MaxLength(2000)]
    string? Description,

    bool IsCompleted
);