const std = @import("std");

pub fn build(b: *std.Build) void {
    const target = b.standardTargetOptions(.{});
    const optimize = b.standardOptimizeOption(.{});
    const zighttp = b.dependency("zighttp", .{ .target = target, .optimize = optimize });
    const exe = b.addExecutable(.{
        .name = "zighttp-target",
        .root_module = b.createModule(.{
            .root_source_file = b.path("src/main.zig"),
            .target = target,
            .optimize = optimize,
            .imports = &.{.{ .name = "zighttp", .module = zighttp.module("zighttp") }},
        }),
    });
    b.installArtifact(exe);
}
