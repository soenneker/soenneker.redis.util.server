using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Soenneker.Redis.Client.Abstract;
using Soenneker.Redis.Util.Abstract;
using Soenneker.Redis.Util.Server.Abstract;
using Soenneker.Tests.HostedUnit;
using StackExchange.Redis;

namespace Soenneker.Redis.Util.Server.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public class RedisServerUtilTests : HostedUnitTest
{
    private readonly IRedisServerUtil _redisServerUtil;
    private readonly IRedisClient _redisClient;

    public RedisServerUtilTests(Host host) : base(host)
    {
        _redisServerUtil = Resolve<IRedisServerUtil>(true);
        _redisClient = Resolve<IRedisClient>(true);
    }

    [Test]
    public async ValueTask Prefix_reads_should_use_supplied_metadata(CancellationToken cancellationToken)
    {
        string prefix = $"redis-server-metadata-test:{Guid.NewGuid():N}:";
        string valueKey = $"{prefix}values:one";
        string hashKey = $"{prefix}hashes:one";
        var context = new TestJsonContext(new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        });
        var typeInfo = context.MetadataDocument;
        var document = new MetadataDocument { DisplayName = "Metadata payload" };
        var redis = Resolve<IRedisUtil>();

        try
        {
            await redis.Set(valueKey, document, typeInfo, cancellationToken: cancellationToken);
            await redis.SetHash(hashKey, "document", JsonSerializer.Serialize(document, typeInfo), cancellationToken: cancellationToken);

            var values = await _redisServerUtil.GetKeyValuesByPrefix($"{prefix}values:", typeInfo, cancellationToken);
            values.Should().NotBeNull();
            values![valueKey].DisplayName.Should().Be(document.DisplayName);

            var composedValues = await _redisServerUtil.GetKeyValuesByPrefix(prefix.TrimEnd(':'), "values", typeInfo, cancellationToken);
            composedValues.Should().NotBeNull();
            composedValues![valueKey].DisplayName.Should().Be(document.DisplayName);

            var hashes = await _redisServerUtil.GetKeyValueHashesByPrefix($"{prefix}hashes:", "document", typeInfo, cancellationToken);
            hashes.Should().NotBeNull();
            hashes![hashKey].DisplayName.Should().Be(document.DisplayName);
        }
        finally
        {
            await redis.Remove(valueKey, cancellationToken: CancellationToken.None);
            await redis.Remove(hashKey, cancellationToken: CancellationToken.None);
        }
    }

    [Test]
    public async System.Threading.Tasks.ValueTask Flush_should_flush(CancellationToken cancellationToken)
    {
        var redisClient = Resolve<IRedisServerUtil>();

       await redisClient.Flush(cancellationToken);
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(500)]
    public async ValueTask RemoveByScan_should_filter_and_delete_in_batches(int batchSize, CancellationToken cancellationToken)
    {
        string prefix = $"redis-server-util-test:{Guid.NewGuid():N}:";
        RedisKey removedOne = $"{prefix}remove:1";
        RedisKey removedTwo = $"{prefix}remove:2";
        RedisKey retained = $"{prefix}retain";
        ConnectionMultiplexer connection = await _redisClient.Get(cancellationToken);
        IDatabase database = connection.GetDatabase();

        try
        {
            (await _redisServerUtil.RemoveByScan(prefix, static _ => true, cancellationToken: cancellationToken)).Should().Be(0);
            await database.StringSetAsync(removedOne, "single");
            (await _redisServerUtil.RemoveByScan(prefix, static _ => true, cancellationToken: cancellationToken)).Should().Be(1);
            await database.StringSetAsync(removedOne, "one");
            await database.StringSetAsync(removedTwo, "two");
            await database.StringSetAsync(retained, "retained");

            long removed = await _redisServerUtil.RemoveByScan(prefix, key => key != retained, batchSize, cancellationToken);

            removed.Should().Be(2);
            (await database.KeyExistsAsync(removedOne)).Should().BeFalse();
            (await database.KeyExistsAsync(removedTwo)).Should().BeFalse();
            (await database.KeyExistsAsync(retained)).Should().BeTrue();
        }
        finally
        {
            await database.KeyDeleteAsync([removedOne, removedTwo, retained]);
        }
    }
}
