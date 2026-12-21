using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Redis.Client.Abstract;
using Soenneker.Redis.Client.Server.Abstract;
using Soenneker.Redis.Util.Abstract;
using Soenneker.Redis.Util.Server.Abstract;
using Soenneker.Redis.Util.Server.Utils;
using StackExchange.Redis;

namespace Soenneker.Redis.Util.Server;

public sealed class RedisServerUtil : IRedisServerUtil
{
    private readonly ILogger<RedisServerUtil> _logger;
    private readonly IRedisUtil _redisUtil;
    private readonly IRedisClient _redisClient;
    private readonly IRedisServerClient _serverClient;

    public RedisServerUtil(ILogger<RedisServerUtil> logger, IRedisUtil redisUtil, IRedisClient redisClient,
        IRedisServerClient serverClient)
    {
        _serverClient = serverClient;
        _logger = logger;
        _redisUtil = redisUtil;
        _redisClient = redisClient;
    }

    [RequiresUnreferencedCode("Reflection-based JSON deserialization requires preserved payload types. Use the overload accepting JsonTypeInfo<T> instead.")]
    [RequiresDynamicCode("Reflection-based JSON deserialization may require runtime code generation. Use the overload accepting JsonTypeInfo<T> instead.")]
    public ValueTask<Dictionary<string, T>?> GetKeyValuesByPrefix<T>(string redisKeyPrefix,
        CancellationToken cancellationToken = default) where T : class
    {
        return ReadByPrefix(redisKeyPrefix, 0,
            static (redis, key, _, token) => redis.Get<T>(key, token), cancellationToken);
    }

    public ValueTask<Dictionary<string, T>?> GetKeyValuesByPrefix<T>(string redisKeyPrefix,
        JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default) where T : class
    {
        if (typeInfo is null)
            return ValueTask.FromException<Dictionary<string, T>?>(new ArgumentNullException(nameof(typeInfo)));

        return ReadByPrefix(redisKeyPrefix, typeInfo,
            static (redis, key, state, token) => redis.Get(key, state, token), cancellationToken);
    }

    public ValueTask<Dictionary<string, string>?> GetKeyValuesByPrefixWithoutDeserialization(
        string redisKeyPrefix, CancellationToken cancellationToken = default)
    {
        return ReadByPrefix(redisKeyPrefix, 0,
            static (redis, key, _, token) => redis.GetString(key, token), cancellationToken);
    }

    [RequiresUnreferencedCode("Reflection-based JSON deserialization requires preserved payload types. Use the overload accepting JsonTypeInfo<T> instead.")]
    [RequiresDynamicCode("Reflection-based JSON deserialization may require runtime code generation. Use the overload accepting JsonTypeInfo<T> instead.")]
    public ValueTask<Dictionary<string, T>?> GetKeyValueHashesByPrefix<T>(string redisKeyPrefix, string field,
        CancellationToken cancellationToken = default) where T : class
    {
        return ReadByPrefix(redisKeyPrefix, field,
            static (redis, key, state, token) => redis.GetHash<T>(key, state, token), cancellationToken);
    }

    public ValueTask<Dictionary<string, T>?> GetKeyValueHashesByPrefix<T>(string redisKeyPrefix, string field,
        JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default) where T : class
    {
        if (typeInfo is null)
            return ValueTask.FromException<Dictionary<string, T>?>(new ArgumentNullException(nameof(typeInfo)));

        return ReadByPrefix(redisKeyPrefix, (field, typeInfo),
            static (redis, key, state, token) => redis.GetHash(key, state.field, state.typeInfo, token), cancellationToken);
    }

    [RequiresUnreferencedCode("Reflection-based JSON deserialization requires preserved payload types. Use the overload accepting JsonTypeInfo<T> instead.")]
    [RequiresDynamicCode("Reflection-based JSON deserialization may require runtime code generation. Use the overload accepting JsonTypeInfo<T> instead.")]
    public ValueTask<Dictionary<string, T>?> GetKeyValuesByPrefix<T>(string cacheKey, string? prefix,
        CancellationToken cancellationToken = default) where T : class
    {
        // BuildKey(...) should return a prefix without '*'. We add wildcard exactly once.
        string redisKeyPrefix = RedisUtil.BuildKey(cacheKey, prefix);
        return GetKeyValuesByPrefix<T>(redisKeyPrefix, cancellationToken);
    }

    public ValueTask<Dictionary<string, T>?> GetKeyValuesByPrefix<T>(string cacheKey, string? prefix,
        JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(typeInfo);

        // BuildKey(...) should return a prefix without '*'. We add wildcard exactly once.
        string redisKeyPrefix = RedisUtil.BuildKey(cacheKey, prefix);
        return GetKeyValuesByPrefix(redisKeyPrefix, typeInfo, cancellationToken);
    }

    public ValueTask<Dictionary<string, string>?> GetKeyValuesByPrefixWithoutDeserialization(string cacheKey,
        string? prefix, CancellationToken cancellationToken = default)
    {
        string redisKeyPrefix = RedisUtil.BuildKey(cacheKey, prefix);
        return GetKeyValuesByPrefixWithoutDeserialization(redisKeyPrefix, cancellationToken);
    }

    public async ValueTask<IAsyncEnumerable<RedisKey>?> GetKeysByPrefix(string redisKeyPrefix,
        CancellationToken cancellationToken = default)
    {
        string pattern = EnsureWildcard(redisKeyPrefix);

        RedisValue redisValue = pattern; // implicit conversion
        return (await _serverClient.Get(cancellationToken).NoSync()).KeysAsync(pattern: redisValue);
    }

    public ValueTask<IAsyncEnumerable<RedisKey>?> GetKeysByPrefix(string cacheKey, string? prefix,
        CancellationToken cancellationToken = default)
    {
        string redisKeyPrefix = RedisUtil.BuildKey(cacheKey, prefix);
        return GetKeysByPrefix(redisKeyPrefix, cancellationToken);
    }

    public async ValueTask<long> RemoveByScan(string? redisKeyPrefix, Func<RedisKey, bool> shouldRemove,
        int batchSize = 500, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(shouldRemove);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

        ConnectionMultiplexer connection = await _redisClient.Get(cancellationToken).NoSync();
        IDatabase database = connection.GetDatabase();
        RedisValue pattern = string.IsNullOrEmpty(redisKeyPrefix) ? default : EnsureWildcard(redisKeyPrefix);
        long removed = 0;
        RedisKey[]? keys = null;

        foreach (System.Net.EndPoint endpoint in connection.GetEndPoints())
        {
            IServer server = connection.GetServer(endpoint);
            if (!server.IsConnected || server.IsReplica)
                continue;

            var keyCount = 0;
            RedisKey first = default;
            await foreach (RedisKey key in server.KeysAsync(database.Database, pattern, pageSize: batchSize)
                                                 .WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (!shouldRemove(key))
                    continue;

                if (keyCount == 0)
                {
                    if (batchSize == 1)
                    {
                        if (await database.KeyDeleteAsync(key).WaitAsync(cancellationToken).NoSync())
                            removed++;
                        continue;
                    }

                    first = key;
                    keyCount = 1;
                    continue;
                }

                keys ??= new RedisKey[batchSize];
                if (keyCount == 1) keys[0] = first;
                keys[keyCount++] = key;
                if (keyCount < batchSize)
                    continue;

                removed += await DeleteBatch(database, keys, keyCount, server.ServerType == ServerType.Cluster,
                    cancellationToken).NoSync();
                keyCount = 0;
            }

            if (keyCount == 1)
            {
                if (await database.KeyDeleteAsync(first).WaitAsync(cancellationToken).NoSync())
                    removed++;
            }
            else if (keyCount > 1)
            {
                removed += await DeleteBatch(database, keys!, keyCount, server.ServerType == ServerType.Cluster,
                    cancellationToken).NoSync();
            }
        }

        return removed;
    }

    public async ValueTask<List<RedisKey>?> GetKeysByPrefixList(string redisKeyPrefix,
        CancellationToken cancellationToken = default)
    {
        IAsyncEnumerable<RedisKey>? result = await GetKeysByPrefix(redisKeyPrefix, cancellationToken).NoSync();

        if (result is null)
            return null;

        var list = new List<RedisKey>();

        await foreach (RedisKey item in result.ConfigureAwait(false).WithCancellation(cancellationToken))
            list.Add(item);

        return list;
    }

    public ValueTask<List<RedisKey>?> GetKeysByPrefixList(string cacheKey, string? prefix,
        CancellationToken cancellationToken = default)
    {
        string redisKeyPrefix = RedisUtil.BuildKey(cacheKey, prefix);
        return GetKeysByPrefixList(redisKeyPrefix, cancellationToken);
    }

    public ValueTask RemoveByPrefix(string cacheKey, string? prefix, bool fireAndForget = false,
        CancellationToken cancellationToken = default)
    {
        string redisPrefixKey = RedisUtil.BuildKey(cacheKey, prefix);
        return RemoveByPrefix(redisPrefixKey, fireAndForget, cancellationToken);
    }

    public async ValueTask RemoveByPrefix(string redisPrefixKey, bool fireAndForget = false,
        CancellationToken cancellationToken = default)
    {
        List<string>? keys = await GetKeyStringsByPrefixList(redisPrefixKey, cancellationToken).NoSync();

        if (keys is null || keys.Count == 0)
            return;

        string pattern = EnsureWildcard(redisPrefixKey);
        Log.RemovingKeys(_logger, pattern);

        foreach (string keyStr in keys)
        {
            try
            {
                await _redisUtil.Remove(keyStr, fireAndForget, cancellationToken).NoSync();
            }
            catch (Exception e)
            {
                Log.RemoveError(_logger, pattern, e);
            }
        }
    }

    public async ValueTask Flush(CancellationToken cancellationToken = default)
    {
        Log.Flushing(_logger);

        try
        {
            IServer client = await _serverClient.Get(cancellationToken).NoSync();

            await client.FlushAllDatabasesAsync().WaitAsync(cancellationToken).NoSync();

            Log.FlushedOk(_logger);
        }
        catch (Exception e)
        {
            Log.FlushError(_logger, e);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string EnsureWildcard(string prefixOrPattern)
    {
        if (prefixOrPattern.Length > 0 && prefixOrPattern[^1] == '*')
            return prefixOrPattern;

        return prefixOrPattern + '*';
    }

    private async ValueTask<Dictionary<string, T>?> ReadByPrefix<T, TState>(string prefix, TState state,
        Func<IRedisUtil, string, TState, CancellationToken, ValueTask<T?>> read, CancellationToken cancellationToken) where T : class
    {
        List<string>? keys = await GetKeyStringsByPrefixList(prefix, cancellationToken).NoSync();
        if (keys is null)
            return null;

        var values = new Dictionary<string, T>(keys.Count);
        if (keys.Count == 0)
            return values;

        // Pipeline independent requests, but consume in scan order so duplicate keys keep the last non-null result.
        const int batchSize = 32;
        ValueTask<T?>[] pending = ArrayPool<ValueTask<T?>>.Shared.Rent(Math.Min(batchSize, keys.Count));
        int started = 0;
        int consumed = 0;
        try
        {
            for (int offset = 0; offset < keys.Count;)
            {
                int count = Math.Min(batchSize, keys.Count - offset);
                started = consumed = 0;
                for (; started < count; started++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    pending[started] = read(_redisUtil, keys[offset + started], state, cancellationToken);
                }

                while (consumed < started)
                {
                    int index = consumed++;
                    T? value = await pending[index].NoSync();
                    if (value is not null)
                        values[keys[offset + index]] = value;
                }

                offset += count;
            }

            return values;
        }
        finally
        {
            // Consume each outstanding ValueTask once, preserving the original failure.
            while (consumed < started)
            {
                try
                {
                    await pending[consumed++].NoSync();
                }
                catch (Exception)
                {
                    // A previous read or cancellation has already failed the batch.
                }
            }

            ArrayPool<ValueTask<T?>>.Shared.Return(pending, clearArray: true);
        }
    }

    private async ValueTask<List<string>?> GetKeyStringsByPrefixList(string redisKeyPrefix,
        CancellationToken cancellationToken)
    {
        IAsyncEnumerable<RedisKey>? result = await GetKeysByPrefix(redisKeyPrefix, cancellationToken).NoSync();

        if (result is null)
            return null;

        List<string>? list = null;

        await foreach (RedisKey item in result.ConfigureAwait(false).WithCancellation(cancellationToken))
            (list ??= new List<string>(64)).Add(item.ToString());

        return list ?? [];
    }

    private static async ValueTask<long> DeleteBatch(IDatabase database, RedisKey[] keys, int keyCount,
        bool isCluster, CancellationToken cancellationToken)
    {
        if (!isCluster)
        {
            if (keyCount == keys.Length)
                return await database.KeyDeleteAsync(keys).WaitAsync(cancellationToken).NoSync();

            var finalKeys = new RedisKey[keyCount];
            Array.Copy(keys, finalKeys, keyCount);
            return await database.KeyDeleteAsync(finalKeys).WaitAsync(cancellationToken).NoSync();
        }

        IBatch batch = database.CreateBatch();
        Task<bool>[] tasks = ArrayPool<Task<bool>>.Shared.Rent(keyCount);

        try
        {
            for (var i = 0; i < keyCount; i++)
                tasks[i] = batch.KeyDeleteAsync(keys[i]);

            batch.Execute();
            long removed = 0;

            for (var i = 0; i < keyCount; i++)
            {
                if (await tasks[i].WaitAsync(cancellationToken).NoSync())
                    removed++;
            }

            return removed;
        }
        finally
        {
            Array.Clear(tasks, 0, keyCount);
            ArrayPool<Task<bool>>.Shared.Return(tasks);
        }
    }
}
