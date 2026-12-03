namespace Kairo.Storage.Redis.Internal;

/// <summary>
/// The Lua scripts of the Redis storage. Redis runs each script alone, so every operation is atomic.
/// Every script starts with <see cref="Library"/> and follows one argument layout: KEYS[1] is a key with
/// the storage's hash tag (it routes the script to the right Redis Cluster node), ARGV[1] the key prefix,
/// ARGV[2..4] how a parent that succeeded, was dead-lettered or was cancelled is described in history
/// reasons (from <see cref="ContinuationRules.DescribeOutcome"/>), and the script's own arguments follow.
/// </summary>
/// <remarks>
/// <para>
/// Keys, all under the prefix "{name}:": job:{id} (a hash), history:{id} (a list of JSON entries),
/// idem:{key}, waiting:{queue} (by due time), processing:{queue} (by lease expiry), owner:{owner},
/// awaiting:{parent}, finished:{state} (by completion), state:{state}, queue:{queue}, children:{parent} and
/// all (by creation), counts (a hash of "queue\nstate" to a count), recurring:{name} with the set
/// recurring, lock:{name}, servers with servers:heartbeat, and the pub/sub channel enqueued.
/// Batches: batch:{id} (a hash), batches (by creation), batches:completed (by completion),
/// batch-jobs:{id} (the batch's jobs, by creation) and awaiting-batch:{id} (its awaiting continuations).
/// Dashboard accounts: user:{normalized name} (a hash) and the set users.
/// </para>
/// <para>
/// Times are microseconds since 1970: Lua numbers are doubles, and these values stay below 2^53, so they
/// are exact. They are passed and stored as strings.
/// </para>
/// <para>
/// Redis does not roll a script back when it fails half-way, so every check that can fail (a duplicate id,
/// a missing parent) runs before the first write.
/// </para>
/// </remarks>
internal static class RedisScripts
{
    /// <summary>Helpers that every script starts with.</summary>
    private const string Library = """
        local P = ARGV[1]
        local OUTCOME = { ['3'] = ARGV[2], ['4'] = ARGV[3], ['5'] = ARGV[4] }

        local function is_waiting(state) return state == 0 or state == 1 end
        local function is_terminal(state) return state == 3 or state == 4 or state == 5 end

        -- The fields of a job as a table, or nil when the job does not exist.
        local function load(id)
            local raw = redis.call('HGETALL', P .. 'job:' .. id)
            if #raw == 0 then return nil end
            local job = {}
            for i = 1, #raw, 2 do job[raw[i]] = raw[i + 1] end
            return job
        end

        local function copy(job)
            local result = {}
            for field, value in pairs(job) do result[field] = value end
            return result
        end

        -- Writes a job's fields; a field set to false is removed.
        local function save(id, job)
            local key = P .. 'job:' .. id
            local sets, removes = {}, {}
            for field, value in pairs(job) do
                if value == false then
                    table.insert(removes, field)
                else
                    table.insert(sets, field)
                    table.insert(sets, value)
                end
            end
            if #sets > 0 then redis.call('HSET', key, unpack(sets)) end
            if #removes > 0 then redis.call('HDEL', key, unpack(removes)) end
        end

        -- The set of the awaiting continuations of a continuation's parent: a job or a batch.
        local function awaiting_key(job)
            if job.parent_batch then return P .. 'awaiting-batch:' .. job.parent_batch end
            return P .. 'awaiting:' .. job.parent
        end

        -- Moves a job between the indexes of its old state (nil for a new job) and its new state.
        local function reindex(id, old, new)
            local new_state = tonumber(new.state)
            local old_state = nil
            if old then
                old_state = tonumber(old.state)
                if is_waiting(old_state) then redis.call('ZREM', P .. 'waiting:' .. old.queue, id) end
                if old_state == 2 then
                    redis.call('ZREM', P .. 'processing:' .. old.queue, id)
                    if old.lease_owner then redis.call('SREM', P .. 'owner:' .. old.lease_owner, id) end
                end
                if old_state == 6 then redis.call('SREM', awaiting_key(old), id) end
                if is_terminal(old_state) then redis.call('ZREM', P .. 'finished:' .. old_state, id) end
                if old_state ~= new_state then redis.call('ZREM', P .. 'state:' .. old_state, id) end
                local field = old.queue .. '\n' .. old_state
                if redis.call('HINCRBY', P .. 'counts', field, -1) <= 0 then redis.call('HDEL', P .. 'counts', field) end
            end

            if is_waiting(new_state) then redis.call('ZADD', P .. 'waiting:' .. new.queue, new.due, id) end
            if new_state == 2 then
                redis.call('ZADD', P .. 'processing:' .. new.queue, new.lease_expires, id)
                redis.call('SADD', P .. 'owner:' .. new.lease_owner, id)
            end
            if new_state == 6 then redis.call('SADD', awaiting_key(new), id) end
            if is_terminal(new_state) then redis.call('ZADD', P .. 'finished:' .. new_state, new.completed, id) end
            if old_state ~= new_state then redis.call('ZADD', P .. 'state:' .. new_state, new.created, id) end
            redis.call('HINCRBY', P .. 'counts', new.queue .. '\n' .. new_state, 1)

            -- Wakes idle workers of every server, like PostgreSQL's NOTIFY.
            if new_state == 1 then redis.call('PUBLISH', P .. 'enqueued', new.queue) end
        end

        -- Appends a history entry; "at" stays a string, since cjson writes numbers with 14 digits only.
        local function history(id, at, state, owner, reason, error_type, error_message, error_details)
            local entry = { at = at, state = state }
            if owner and owner ~= '' then entry.owner = owner end
            if reason and reason ~= '' then entry.reason = reason end
            if error_type then
                entry.errorType = error_type
                entry.errorMessage = error_message or ''
                if error_details then entry.errorDetails = error_details end
            end
            redis.call('RPUSH', P .. 'history:' .. id, cjson.encode(entry))
        end

        local function runs(continue_when, parent_state)
            if continue_when == 2 then return true end
            if continue_when == 0 then return parent_state == 3 end
            if continue_when == 1 then return parent_state == 4 end
            return false
        end

        local function released_reason(parent_id, parent_state)
            return 'Parent job ' .. parent_id .. ' ' .. OUTCOME[tostring(parent_state)] .. '.'
        end

        local function cancelled_reason(parent_id, parent_state)
            return 'Cancelled: parent job ' .. parent_id .. ' ' .. OUTCOME[tostring(parent_state)] .. '.'
        end

        -- Enqueues or cancels the continuations of a finished job; a cancelled one resolves its own in turn.
        local function resolve_continuations(parent_id, parent_state, now)
            local pending = { { parent_id, parent_state } }
            local next_index = 1
            while next_index <= #pending do
                local finished_id, finished_state = pending[next_index][1], pending[next_index][2]
                next_index = next_index + 1
                local awaiting_key = P .. 'awaiting:' .. finished_id
                local children = redis.call('SMEMBERS', awaiting_key)
                table.sort(children)
                for _, child_id in ipairs(children) do
                    local old = load(child_id)
                    if old and tonumber(old.state) == 6 then
                        local new = copy(old)
                        local reason
                        if runs(tonumber(old.continue_when or '0'), finished_state) then
                            new.state = '1'
                            new.due = now
                            reason = released_reason(finished_id, finished_state)
                        else
                            new.state = '5'
                            new.completed = now
                            reason = cancelled_reason(finished_id, finished_state)
                            table.insert(pending, { child_id, 5 })
                        end
                        save(child_id, new)
                        reindex(child_id, old, new)
                        history(child_id, now, tonumber(new.state), nil, reason)
                    end
                end
                redis.call('DEL', awaiting_key)
            end
        end

        -- The fields of a batch as a table, or nil when the batch does not exist.
        local function load_batch(id)
            local raw = redis.call('HGETALL', P .. 'batch:' .. id)
            if #raw == 0 then return nil end
            local batch = {}
            for i = 1, #raw, 2 do batch[raw[i]] = raw[i + 1] end
            return batch
        end

        -- As BatchRules: a completed batch stands for a parent that succeeded (3) when no job failed, else for
        -- one that was dead-lettered (4); the reasons use BatchRules.DescribeOutcome's words.
        local function batch_outcome(batch)
            if tonumber(batch.failed) == 0 then return 3 end
            return 4
        end

        local function batch_description(batch)
            if tonumber(batch.failed) == 0 then return 'succeeded' end
            return 'finished with ' .. batch.failed .. ' of ' .. batch.job_count .. ' jobs failed'
        end

        -- Decides a continuation of a completed batch: the new state and the history reason.
        local function resolve_for_batch(continue_when, batch)
            if runs(continue_when, batch_outcome(batch)) then
                return '1', 'Batch ' .. batch.id .. ' ' .. batch_description(batch) .. '.'
            end
            return '5', 'Cancelled: batch ' .. batch.id .. ' ' .. batch_description(batch) .. '.'
        end

        -- Counts a finished job of a batch (BatchRules.RecordFinishedJob). When it completes the batch, enqueues or
        -- cancels the batch's continuations; a cancelled one resolves its own continuations in turn.
        local function count_finished_batch_job(batch_id, job_state, now)
            local batch = load_batch(batch_id)
            if not batch or batch.completed then return end
            local key = P .. 'batch:' .. batch_id
            if job_state == 3 then
                batch.succeeded = tostring(redis.call('HINCRBY', key, 'succeeded', 1))
            else
                batch.failed = tostring(redis.call('HINCRBY', key, 'failed', 1))
            end
            if tonumber(batch.succeeded) + tonumber(batch.failed) < tonumber(batch.job_count) then return end

            redis.call('HSET', key, 'completed', now)
            redis.call('ZADD', P .. 'batches:completed', now, batch_id)
            local awaiting = P .. 'awaiting-batch:' .. batch_id
            local children = redis.call('SMEMBERS', awaiting)
            table.sort(children)
            for _, child_id in ipairs(children) do
                local old = load(child_id)
                if old and tonumber(old.state) == 6 then
                    local new = copy(old)
                    local state, reason = resolve_for_batch(tonumber(old.continue_when or '0'), batch)
                    new.state = state
                    if state == '1' then new.due = now else new.completed = now end
                    save(child_id, new)
                    reindex(child_id, old, new)
                    history(child_id, now, tonumber(state), nil, reason)
                    if state == '5' then resolve_continuations(child_id, 5, now) end
                end
            end
            redis.call('DEL', awaiting)
        end

        -- Reads "count, field, value, field, value, ..." from ARGV at position, into a table.
        local function read_fields(position)
            local count = tonumber(ARGV[position])
            local fields = {}
            for i = 0, count - 1 do
                fields[ARGV[position + 1 + i * 2]] = ARGV[position + 2 + i * 2]
            end
            return fields, position + 1 + count * 2
        end

        -- Stores a new job, or returns the id of the job with the same idempotency key. A continuation of a
        -- finished parent is enqueued or cancelled at once. Returns the id, or an error reply.
        local function create(job)
            if job.idem then
                local existing = redis.call('GET', P .. 'idem:' .. job.idem)
                if existing then return existing end
            end
            if redis.call('EXISTS', P .. 'job:' .. job.id) == 1 then return redis.error_reply('KAIRO_DUPLICATE_ID') end

            local reason = nil
            if tonumber(job.state) == 6 and job.parent_batch then
                local batch = load_batch(job.parent_batch)
                if not batch then return redis.error_reply('KAIRO_BATCH_NOT_FOUND') end
                if batch.completed then
                    local state
                    state, reason = resolve_for_batch(tonumber(job.continue_when or '0'), batch)
                    job.state = state
                    if state == '1' then job.due = job.created else job.completed = job.created end
                end
            elseif tonumber(job.state) == 6 then
                local parent = load(job.parent)
                if not parent then return redis.error_reply('KAIRO_PARENT_NOT_FOUND') end
                local parent_state = tonumber(parent.state)
                if is_terminal(parent_state) then
                    if runs(tonumber(job.continue_when or '0'), parent_state) then
                        job.state = '1'
                        job.due = job.created
                        reason = released_reason(job.parent, parent_state)
                    else
                        job.state = '5'
                        job.completed = job.created
                        reason = cancelled_reason(job.parent, parent_state)
                    end
                end
            end

            save(job.id, job)
            reindex(job.id, nil, job)
            redis.call('ZADD', P .. 'all', job.created, job.id)
            redis.call('ZADD', P .. 'queue:' .. job.queue, job.created, job.id)
            if job.parent then redis.call('ZADD', P .. 'children:' .. job.parent, job.created, job.id) end
            if job.batch then redis.call('ZADD', P .. 'batch-jobs:' .. job.batch, job.created, job.id) end
            if job.idem then redis.call('SET', P .. 'idem:' .. job.idem, job.id) end
            history(job.id, job.created, tonumber(job.state), nil, reason)
            return job.id
        end

        local function is_error(result)
            return type(result) == 'table' and result.err ~= nil
        end

        """;

    /// <summary>ARGV[5..]: the job's fields as "count, field, value, ...". Returns the job id.</summary>
    public const string Create = Library + """
        local job = read_fields(5)
        return create(job)
        """;

    /// <summary>
    /// ARGV[5..]: now, max count, owner, lease end, then the queues. Takes jobs whose lease expired first, then
    /// due jobs by due time and id. Returns every taken job as a list of its hash fields.
    /// </summary>
    public const string Acquire = Library + """
        local now, max, owner, lease_end = ARGV[5], tonumber(ARGV[6]), ARGV[7], ARGV[8]
        local expired, due = {}, {}
        for i = 9, #ARGV do
            local queue = ARGV[i]
            local lost = redis.call('ZRANGEBYSCORE', P .. 'processing:' .. queue, '-inf', now, 'WITHSCORES', 'LIMIT', 0, max)
            for j = 1, #lost, 2 do table.insert(expired, { lost[j], tonumber(lost[j + 1]) }) end
            local ready = redis.call('ZRANGEBYSCORE', P .. 'waiting:' .. queue, '-inf', now, 'WITHSCORES', 'LIMIT', 0, max)
            for j = 1, #ready, 2 do table.insert(due, { ready[j], tonumber(ready[j + 1]) }) end
        end
        local function by_score_then_id(a, b)
            if a[2] ~= b[2] then return a[2] < b[2] end
            return a[1] < b[1]
        end
        table.sort(expired, by_score_then_id)
        table.sort(due, by_score_then_id)

        local taken = {}
        local function take(id, lease_was_lost)
            local old = load(id)
            local new = copy(old)
            new.state = '2'
            new.attempt = tostring(tonumber(old.attempt) + 1)
            new.lease_owner = owner
            new.lease_expires = lease_end
            save(id, new)
            reindex(id, old, new)
            local reason = nil
            if lease_was_lost then reason = 'The previous lease expired.' end
            history(id, now, 2, owner, reason)
            table.insert(taken, redis.call('HGETALL', P .. 'job:' .. id))
        end
        for _, candidate in ipairs(expired) do
            if #taken >= max then break end
            take(candidate[1], true)
        end
        for _, candidate in ipairs(due) do
            if #taken >= max then break end
            take(candidate[1], false)
        end
        return taken
        """;

    /// <summary>ARGV[5..]: owner, lease end, then the job ids. Returns the ids whose lease was extended.</summary>
    public const string RenewLeases = Library + """
        local owner, lease_end = ARGV[5], ARGV[6]
        local renewed = {}
        for i = 7, #ARGV do
            local id = ARGV[i]
            local job = redis.call('HMGET', P .. 'job:' .. id, 'state', 'lease_owner', 'queue')
            if job[1] == '2' and job[2] == owner then
                redis.call('HSET', P .. 'job:' .. id, 'lease_expires', lease_end)
                redis.call('ZADD', P .. 'processing:' .. job[3], lease_end, id)
                table.insert(renewed, id)
            end
        end
        return renewed
        """;

    /// <summary>
    /// ARGV[5..]: id, owner, new state, now, due ("" keeps it), undo attempt ("1"), completed ("" for none),
    /// reason, has error ("1"), error type, error message, has details ("1"), error details.
    /// Returns 1, or 0 when the owner no longer owns the job.
    /// </summary>
    public const string Transition = Library + """
        local id, owner, new_state, now = ARGV[5], ARGV[6], ARGV[7], ARGV[8]
        local old = load(id)
        if not old or old.state ~= '2' or old.lease_owner ~= owner then return 0 end

        local new = copy(old)
        new.state = new_state
        if ARGV[9] ~= '' then new.due = ARGV[9] end
        if ARGV[10] == '1' then new.attempt = tostring(tonumber(old.attempt) - 1) end
        new.lease_owner = false
        new.lease_expires = false
        if ARGV[11] ~= '' then new.completed = ARGV[11] else new.completed = false end

        local error_type, error_message, error_details = nil, nil, nil
        if ARGV[13] == '1' then
            error_type, error_message = ARGV[14], ARGV[15]
            new.err_type = error_type
            new.err_msg = error_message
            if ARGV[16] == '1' then
                error_details = ARGV[17]
                new.err_details = error_details
            else
                new.err_details = false
            end
        end

        save(id, new)
        reindex(id, old, new)
        history(id, now, tonumber(new_state), owner, ARGV[12], error_type, error_message, error_details)

        if is_terminal(tonumber(new_state)) then
            resolve_continuations(id, tonumber(new_state), now)
            if new.batch then count_finished_batch_job(new.batch, tonumber(new_state), now) end
        end
        return 1
        """;

    /// <summary>ARGV[5..]: the recurring job's fields as "count, field, value, ...". Replaces the record.</summary>
    public const string SaveRecurring = Library + """
        local record = read_fields(5)
        local key = P .. 'recurring:' .. record.name
        redis.call('DEL', key)
        local sets = {}
        for field, value in pairs(record) do
            table.insert(sets, field)
            table.insert(sets, value)
        end
        redis.call('HSET', key, unpack(sets))
        redis.call('SADD', P .. 'recurring', record.name)
        return 1
        """;

    /// <summary>
    /// ARGV[5..]: name, expected next run ("" for none), new next run ("" for none), now, then the number of
    /// jobs and each job's fields. Returns 1, or 0 when another scheduler advanced it first.
    /// </summary>
    public const string AdvanceRecurring = Library + """
        local name, expected, next_run, now = ARGV[5], ARGV[6], ARGV[7], ARGV[8]
        local key = P .. 'recurring:' .. name
        if redis.call('EXISTS', key) == 0 then return 0 end
        local stored = redis.call('HGET', key, 'next_run')
        if (stored or '') ~= expected then return 0 end

        local jobs = {}
        local position = 10
        for i = 1, tonumber(ARGV[9]) do
            local job
            job, position = read_fields(position)
            table.insert(jobs, job)
        end

        local last_job_id = nil
        for _, job in ipairs(jobs) do
            local result = create(job)
            if is_error(result) then return result end
            last_job_id = result
        end

        if next_run ~= '' then redis.call('HSET', key, 'next_run', next_run) else redis.call('HDEL', key, 'next_run') end
        redis.call('HSET', key, 'updated', now)
        if last_job_id then redis.call('HSET', key, 'last_job', last_job_id) end
        return 1
        """;

    /// <summary>ARGV[5..]: name, owner, now, expires. Returns 1 when the owner holds the lock afterwards.</summary>
    public const string TryAcquireLock = Library + """
        local key = P .. 'lock:' .. ARGV[5]
        local owner, now, expires = ARGV[6], tonumber(ARGV[7]), ARGV[8]
        local held = redis.call('HMGET', key, 'owner', 'expires')
        if held[1] and held[1] ~= owner and tonumber(held[2]) > now then return 0 end
        redis.call('HSET', key, 'owner', owner, 'expires', expires)
        return 1
        """;

    /// <summary>ARGV[5..]: name, owner. Frees the lock when the owner holds it.</summary>
    public const string ReleaseLock = Library + """
        local key = P .. 'lock:' .. ARGV[5]
        if redis.call('HGET', key, 'owner') == ARGV[6] then redis.call('DEL', key) end
        return 1
        """;

    /// <summary>ARGV[5..]: server id, its JSON, heartbeat time.</summary>
    public const string Heartbeat = Library + """
        redis.call('HSET', P .. 'servers', ARGV[5], ARGV[6])
        redis.call('ZADD', P .. 'servers:heartbeat', ARGV[7], ARGV[5])
        return 1
        """;

    /// <summary>ARGV[5]: server id.</summary>
    public const string RemoveServer = Library + """
        redis.call('HDEL', P .. 'servers', ARGV[5])
        redis.call('ZREM', P .. 'servers:heartbeat', ARGV[5])
        return 1
        """;

    /// <summary>
    /// ARGV[5..]: heartbeat before, now. Removes the servers without a heartbeat since then, and ends the
    /// unexpired leases of their jobs at now. Returns the removed ids and the number of released jobs.
    /// </summary>
    public const string RemoveDeadServers = Library + """
        local heartbeat_before, now = ARGV[5], tonumber(ARGV[6])
        local dead = redis.call('ZRANGEBYSCORE', P .. 'servers:heartbeat', '-inf', '(' .. heartbeat_before)
        table.sort(dead)
        local released = 0
        for _, server_id in ipairs(dead) do
            redis.call('HDEL', P .. 'servers', server_id)
            redis.call('ZREM', P .. 'servers:heartbeat', server_id)
            for _, job_id in ipairs(redis.call('SMEMBERS', P .. 'owner:' .. server_id)) do
                local job = redis.call('HMGET', P .. 'job:' .. job_id, 'state', 'lease_owner', 'lease_expires', 'queue')
                if job[1] == '2' and job[2] == server_id and tonumber(job[3]) > now then
                    redis.call('HSET', P .. 'job:' .. job_id, 'lease_expires', ARGV[6])
                    redis.call('ZADD', P .. 'processing:' .. job[4], ARGV[6], job_id)
                    released = released + 1
                end
            end
        end
        return { dead, released }
        """;

    /// <summary>
    /// ARGV[5..]: state ("" for any), queue ("" for any), parent ("" for any), batch ("" for any), offset, limit.
    /// Returns the ids of one page of matching jobs, newest first (by creation, then by id, both descending).
    /// </summary>
    public const string ListJobs = Library + """
        local state, queue, parent, batch_id = ARGV[5], ARGV[6], ARGV[7], ARGV[8]
        local offset, limit = tonumber(ARGV[9]), tonumber(ARGV[10])

        -- The narrowest index; the other filters are checked on each job.
        local index, check_state, check_queue, check_parent = P .. 'all', state ~= '', queue ~= '', false
        if batch_id ~= '' then
            index = P .. 'batch-jobs:' .. batch_id
            check_parent = parent ~= ''
        elseif parent ~= '' then
            index = P .. 'children:' .. parent
        elseif state ~= '' then
            index = P .. 'state:' .. state
            check_state = false
        elseif queue ~= '' then
            index = P .. 'queue:' .. queue
            check_queue = false
        end

        local page, skipped, start, batch = {}, 0, 0, 500
        while #page < limit do
            local ids = redis.call('ZREVRANGE', index, start, start + batch - 1)
            if #ids == 0 then break end
            for _, id in ipairs(ids) do
                local matches = true
                if check_state or check_queue or check_parent then
                    local job = redis.call('HMGET', P .. 'job:' .. id, 'state', 'queue', 'parent')
                    if check_state and job[1] ~= state then matches = false end
                    if check_queue and job[2] ~= queue then matches = false end
                    if check_parent and job[3] ~= parent then matches = false end
                end
                if matches then
                    if skipped < offset then
                        skipped = skipped + 1
                    elseif #page < limit then
                        table.insert(page, id)
                    end
                end
            end
            start = start + batch
        end
        return page
        """;

    /// <summary>
    /// ARGV[5..]: a terminal state, completed before, max count. Deletes the oldest matching jobs with their
    /// history and index entries, and returns how many it deleted.
    /// </summary>
    public const string DeleteFinished = Library + """
        local state, before, max = ARGV[5], ARGV[6], tonumber(ARGV[7])
        local ids = redis.call('ZRANGEBYSCORE', P .. 'finished:' .. state, '-inf', '(' .. before, 'LIMIT', 0, max)
        for _, id in ipairs(ids) do
            local job = load(id)
            if job then
                redis.call('ZREM', P .. 'finished:' .. state, id)
                redis.call('ZREM', P .. 'state:' .. state, id)
                redis.call('ZREM', P .. 'all', id)
                redis.call('ZREM', P .. 'queue:' .. job.queue, id)
                if job.parent then redis.call('ZREM', P .. 'children:' .. job.parent, id) end
                if job.batch then redis.call('ZREM', P .. 'batch-jobs:' .. job.batch, id) end
                local field = job.queue .. '\n' .. state
                if redis.call('HINCRBY', P .. 'counts', field, -1) <= 0 then redis.call('HDEL', P .. 'counts', field) end
                if job.idem and redis.call('GET', P .. 'idem:' .. job.idem) == id then redis.call('DEL', P .. 'idem:' .. job.idem) end
                redis.call('DEL', P .. 'job:' .. id, P .. 'history:' .. id, P .. 'awaiting:' .. id)
            end
        end
        return #ids
        """;

    /// <summary>ARGV[5..]: id, now, reason. Returns 1, or 0 when the job is missing or not dead-lettered or cancelled.</summary>
    public const string Requeue = Library + """
        local id, now, reason = ARGV[5], ARGV[6], ARGV[7]
        local old = load(id)
        if not old or (old.state ~= '4' and old.state ~= '5') then return 0 end
        local new = copy(old)
        new.state = '1'
        new.due = now
        new.attempt = '0'
        new.completed = false
        save(id, new)
        reindex(id, old, new)
        history(id, now, 1, nil, reason)

        -- A job of a batch that has not completed is uncounted (BatchRules.RecordRequeuedJob).
        if old.batch then
            local batch = load_batch(old.batch)
            if batch and not batch.completed then redis.call('HINCRBY', P .. 'batch:' .. old.batch, 'failed', -1) end
        end
        return 1
        """;

    /// <summary>
    /// ARGV[5..]: batch id, created, job count, then the number of jobs and each job's fields. Every check runs
    /// before the first write, so a failure stores nothing. Returns 1.
    /// </summary>
    public const string CreateBatch = Library + """
        local batch_id, created, job_count = ARGV[5], ARGV[6], ARGV[7]
        if redis.call('EXISTS', P .. 'batch:' .. batch_id) == 1 then return redis.error_reply('KAIRO_DUPLICATE_BATCH') end

        local jobs = {}
        local position = 9
        for i = 1, tonumber(ARGV[8]) do
            local job
            job, position = read_fields(position)
            if redis.call('EXISTS', P .. 'job:' .. job.id) == 1 then return redis.error_reply('KAIRO_DUPLICATE_ID') end
            table.insert(jobs, job)
        end

        redis.call('HSET', P .. 'batch:' .. batch_id, 'id', batch_id, 'created', created, 'job_count', job_count,
            'succeeded', '0', 'failed', '0')
        redis.call('ZADD', P .. 'batches', created, batch_id)
        for _, job in ipairs(jobs) do create(job) end
        return 1
        """;

    /// <summary>
    /// ARGV[5..]: completed before, max count. Deletes the oldest completed batches before that time, and returns
    /// how many it deleted. Their jobs, and the index of the jobs of each batch, are kept.
    /// </summary>
    public const string DeleteFinishedBatches = Library + """
        local before, max = ARGV[5], tonumber(ARGV[6])
        local ids = redis.call('ZRANGEBYSCORE', P .. 'batches:completed', '-inf', '(' .. before, 'LIMIT', 0, max)
        for _, id in ipairs(ids) do
            redis.call('DEL', P .. 'batch:' .. id)
            redis.call('ZREM', P .. 'batches', id)
            redis.call('ZREM', P .. 'batches:completed', id)
        end
        return #ids
        """;

    /// <summary>
    /// ARGV[5..]: "create" or "replace", then the account's fields as "count, field, value, ...". Creating returns 0
    /// when the account exists; replacing returns 0 when it does not. Otherwise stores it and returns 1.
    /// </summary>
    public const string SaveUser = Library + """
        local mode = ARGV[5]
        local user = read_fields(6)
        local key = P .. 'user:' .. user.normalized
        local exists = redis.call('EXISTS', key) == 1
        if mode == 'create' and exists then return 0 end
        if mode == 'replace' and not exists then return 0 end
        redis.call('DEL', key)
        local sets = {}
        for field, value in pairs(user) do
            table.insert(sets, field)
            table.insert(sets, value)
        end
        redis.call('HSET', key, unpack(sets))
        redis.call('SADD', P .. 'users', user.normalized)
        return 1
        """;

    /// <summary>ARGV[5]: the normalized name. Returns 1, or 0 when the account does not exist.</summary>
    public const string DeleteUser = Library + """
        local removed = redis.call('DEL', P .. 'user:' .. ARGV[5])
        redis.call('SREM', P .. 'users', ARGV[5])
        return removed
        """;

    /// <summary>ARGV[5..]: name, paused ("1" or "0"), now. Returns 1, or 0 when the recurring job is missing.</summary>
    public const string SetRecurringPaused = Library + """
        local key = P .. 'recurring:' .. ARGV[5]
        if redis.call('EXISTS', key) == 0 then return 0 end
        redis.call('HSET', key, 'paused', ARGV[6], 'updated', ARGV[7])
        return 1
        """;
}
