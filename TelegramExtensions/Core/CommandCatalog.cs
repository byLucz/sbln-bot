using System.Linq.Expressions;
using System.Reflection;

namespace sblngavnav6.TelegramExtensions.Core;

internal sealed class CommandCatalog
{
    private readonly Dictionary<string, CommandDescriptor> _commands = new(StringComparer.OrdinalIgnoreCase);

    public CommandCatalog(IEnumerable<Type> moduleTypes)
    {
        foreach (var moduleType in moduleTypes)
        {
            var moduleChecks = moduleType.GetCustomAttributes<PreconditionAttribute>(inherit: true).ToArray();
            foreach (var method in moduleType.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public))
            {
                if (method.GetCustomAttribute<CommandAttribute>() is not { } command) continue;
                if (method.IsStatic || method.ContainsGenericParameters || method.GetParameters().Length != 0 ||
                    (method.ReturnType != typeof(Task) && method.ReturnType != typeof(Task<bool>)))
                    throw new InvalidOperationException($"Telegram command {moduleType.Name}.{method.Name} must be an instance method returning Task or Task<bool> without parameters. Read arguments from Context.Arguments.");

                var module = Expression.Parameter(typeof(TelegramModuleBase));
                var call = Expression.Call(Expression.Convert(module, moduleType), method);
                Func<TelegramModuleBase, Task<bool>> execute;
                if (method.ReturnType == typeof(Task<bool>))
                {
                    execute = Expression.Lambda<Func<TelegramModuleBase, Task<bool>>>(call, module).Compile();
                }
                else
                {
                    var rawExecute = Expression.Lambda<Func<TelegramModuleBase, Task>>(
                        Expression.Convert(call, typeof(Task)), module).Compile();
                    execute = moduleInstance => WrapTaskAsync(rawExecute(moduleInstance));
                }
                var checks = moduleChecks.Concat(method.GetCustomAttributes<PreconditionAttribute>(inherit: true)).ToArray();
                var descriptor = new CommandDescriptor(command.Name, moduleType, execute, checks);
                var aliases = method.GetCustomAttribute<AliasAttribute>()?.Aliases ?? [];
                foreach (var name in new[] { command.Name }.Concat(aliases))
                {
                    if (string.IsNullOrWhiteSpace(name) || name.Any(c => char.IsWhiteSpace(c) || c is '/' or '@'))
                        throw new InvalidOperationException($"Invalid Telegram command name in {moduleType.Name}.{method.Name}.");
                    if (!_commands.TryAdd(name, descriptor))
                        throw new InvalidOperationException($"Duplicate Telegram command or alias: {name}.");
                }
            }
        }
    }

    public bool TryGet(string name, out CommandDescriptor command) => _commands.TryGetValue(name, out command!);

    private static async Task<bool> WrapTaskAsync(Task task)
    {
        await task.ConfigureAwait(false);
        return true;
    }
}

internal sealed record CommandDescriptor(string Name, Type ModuleType, Func<TelegramModuleBase, Task<bool>> Execute,
    IReadOnlyList<PreconditionAttribute> Preconditions);
