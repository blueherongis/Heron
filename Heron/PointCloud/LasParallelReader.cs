using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using LASzip.Net;

namespace Heron
{
    /// <summary>
    /// Reads a LAS or LAZ file on several threads.  A LAZ file is compressed in chunks (usually of 50,000 points) that can be unpacked
    /// separately, so each thread has its own reader and unpacks whole chunks.  The results are handed back in file order, so the
    /// caller sees the same sequence as a single reader would give.
    /// </summary>
    ///How it works, in short:
    ///  - The file is split into blocks of about 200,000 points.
    ///  - A few worker threads each open the file with their own reader, take the next block number, jump to that block's first
    ///    point (seek_point), and run work on it.  A reader can't be shared between threads, which is why each has its own.
    ///  - The calling thread waits for block 0, hands its result to inOrder, then block 1, and so on, so results arrive in file order
    ///    even when the blocks finish out of order.
    ///  - Workers wait if they get too far ahead, so only a few finished blocks are held in memory at once.
    ///"lock (gate)" lets only one thread at a time change the shared lists; Monitor.Wait sleeps until another thread calls
    ///Monitor.PulseAll to say something changed.
    internal static class LasParallelReader
    {
        /// <summary>Total number of points, from the header.</summary>
        public static long PointCount(laszip reader)
        {
            var h = reader.header;
            ///LAS 1.4 files can hold more points than the older count field allows, so they have a second, larger count
            return h.version_minor >= 4 && h.extended_number_of_point_records > 0
                ? (long)h.extended_number_of_point_records
                : h.number_of_point_records;
        }

        /// <summary>
        /// Splits the file into blocks of whole chunks and runs work on each block on a worker thread, with that thread's own reader
        /// positioned at the block's first point.  work must read exactly count points.  inOrder then gets each block's result on the
        /// calling thread, in file order.  At most a few blocks wait in memory at a time.
        /// </summary>
        ///<T> means the caller chooses what type each block's result is (Import LAZ uses its points; Las2Las Clip uses the points to write).
        ///work is a function that reads the block: Func<laszip, long, long, T> takes the reader, the first point and the number of
        ///points, and returns a T.  inOrder is an Action<T>: a function that takes a T and returns nothing.
        public static void Read<T>(string path, Func<laszip, long, long, T> work, Action<T> inOrder, CancellationToken cancel, int threads = 0)
        {
            ///Step 1: how many points there are
            long count;
            var probe = new laszip();
            Check(probe, probe.open_reader(path, out bool compressed), "open " + path);
            try { count = PointCount(probe); }
            finally { probe.close_reader(); }
            if (count == 0) return;

            ///Step 2: the block size.  Blocks start where a compressed chunk starts, because jumping into the middle of a chunk means
            ///unpacking it from its start.  Files with chunks of varying size (such as COPC) report uint.MaxValue, and get 50,000.
            uint chunk = compressed ? ChunkSize(path) : 0;
            long blockSize = chunk == 0 || chunk == uint.MaxValue ? 50000 : chunk;
            ///Blocks of about 200,000 points keep seeking rare without making one thread wait long for the others
            blockSize *= Math.Max(1, 200000 / blockSize);
            long blockCount = (count + blockSize - 1) / blockSize;

            ///Step 3: up to 8 threads, leaving one core for Rhino
            if (threads <= 0) threads = Math.Max(1, Math.Min(8, Environment.ProcessorCount - 1));
            threads = (int)Math.Min(threads, blockCount);

            ///What the threads share: each block's result, whether it is ready, any errors, the next block to take, and how far the caller has got
            var results = new T[blockCount];
            var ready = new bool[blockCount];
            var failures = new List<Exception>();
            long nextBlock = -1;
            var gate = new object();
            ///Workers may run ahead of the caller by this many blocks
            int window = threads * 3;
            long consumed = 0;

            ///stop is cancelled if the caller cancels, or if any worker fails, so the other workers stop too
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                ///Step 4: start the workers.  Each one runs the code inside StartNew(() => { ... }) on its own thread.
                var workers = Enumerable.Range(0, threads).Select(_ => Task.Factory.StartNew(() =>
                {
                    var reader = new laszip();
                    try
                    {
                        Check(reader, reader.open_reader(path, out bool _), "open " + path);
                        long position = 0;
                        while (true)
                        {
                            ///Take the next block number.  Interlocked makes sure two threads never get the same one.
                            long block = Interlocked.Increment(ref nextBlock);
                            if (block >= blockCount) return;
                            lock (gate)
                            {
                                ///Wait while this block is too far ahead of what the caller has used
                                while (block >= consumed + window && !stop.IsCancellationRequested) Monitor.Wait(gate, 100);
                            }
                            stop.Token.ThrowIfCancellationRequested();

                            long start = block * blockSize;
                            long n = Math.Min(blockSize, count - start);
                            ///Jump to the block's first point, unless this reader is already there
                            if (position != start) Check(reader, reader.seek_point(start), "move to point " + start);
                            var result = work(reader, start, n);
                            position = start + n;
                            lock (gate)
                            {
                                results[block] = result;
                                ready[block] = true;
                                Monitor.PulseAll(gate);
                            }
                        }
                    }
                    ///Remember the error, so the caller can report it, and stop the other workers
                    catch (Exception ex)
                    {
                        lock (gate)
                        {
                            if (!(ex is OperationCanceledException)) failures.Add(ex);
                            Monitor.PulseAll(gate);
                        }
                        stop.Cancel();
                    }
                    finally
                    {
                        reader.close_reader();
                    }
                }, TaskCreationOptions.LongRunning)).ToArray();

                try
                {
                    ///Step 5: on the calling thread, hand each block's result to inOrder, in file order
                    for (long block = 0; block < blockCount; block++)
                    {
                        T result;
                        lock (gate)
                        {
                            while (!ready[block] && failures.Count == 0 && !stop.IsCancellationRequested) Monitor.Wait(gate, 100);
                            if (failures.Count > 0) break;
                            cancel.ThrowIfCancellationRequested();
                            if (!ready[block]) break;
                            result = results[block];
                            ///Let the block's memory go once it has been handed over
                            results[block] = default;
                        }
                        inOrder(result);
                        lock (gate)
                        {
                            consumed = block + 1;
                            Monitor.PulseAll(gate);
                        }
                    }
                }
                finally
                {
                    stop.Cancel();
                    lock (gate) Monitor.PulseAll(gate);
                    ///Wait for every worker to finish before returning, even after an error, so no thread is left reading the file
                    Task.WaitAll(workers.Select(t => t.ContinueWith(_ => { })).ToArray());
                }
                if (failures.Count > 0) throw failures[0];
                cancel.ThrowIfCancellationRequested();
            }
        }

        /// <summary>The chunk size from the LASzip VLR, which the library reads but does not show.  0 if it cannot be found.</summary>
        ///The LAS header keeps the header size at byte 94, and where the points start and how many VLRs there are at byte 96.
        ///Each VLR has a 54-byte header with its name at byte 2 and its length at byte 20.  In the LASzip VLR, the chunk size
        ///is 12 bytes into its data.
        public static uint ChunkSize(string path)
        {
            try
            {
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new BinaryReader(file))
                {
                    file.Position = 94;
                    ushort headerSize = reader.ReadUInt16();
                    file.Position = 96;
                    uint offsetToPoints = reader.ReadUInt32();
                    uint vlrCount = reader.ReadUInt32();
                    long position = headerSize;
                    for (uint i = 0; i < vlrCount && position + 54 <= offsetToPoints; i++)
                    {
                        file.Position = position + 2;
                        string userId = System.Text.Encoding.ASCII.GetString(reader.ReadBytes(16)).TrimEnd('\0');
                        ushort recordId = reader.ReadUInt16();
                        ushort length = reader.ReadUInt16();
                        if (userId == "laszip encoded" && recordId == 22204 && length >= 16)
                        {
                            file.Position = position + 54 + 12;
                            return reader.ReadUInt32();
                        }
                        position += 54 + length;
                    }
                }
            }
            catch (Exception)
            {
                // Fall back to the usual chunk size
            }
            return 0;
        }

        /// <summary>Copies every field of a point, so it can be kept after the reader moves on.</summary>
        ///Las2Las Clip keeps points to write later, but LASzip reuses one point object, so each kept point must be copied.
        ///Some of laszip_point's fields are private, so a normal copy can't reach them.  BuildCopier writes a small copying
        ///function at startup, using reflection to find every field, and compiles it so it runs as fast as hand-written code.
        public static readonly Func<laszip_point, laszip_point> CopyPoint = BuildCopier();

        private static Func<laszip_point, laszip_point> BuildCopier()
        {
            var source = Expression.Parameter(typeof(laszip_point), "source");
            var copy = Expression.Variable(typeof(laszip_point), "copy");
            var body = new List<Expression> { Expression.Assign(copy, Expression.New(typeof(laszip_point))) };
            var clone = typeof(Array).GetMethod(nameof(Array.Clone));
            foreach (var field in typeof(laszip_point).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                Expression value = Expression.Field(source, field);
                if (field.IsInitOnly)
                {
                    ///A read-only array is created with the point, so copy into it
                    if (field.FieldType.IsArray)
                        body.Add(Expression.Call(typeof(Array).GetMethod(nameof(Array.Copy), new[] { typeof(Array), typeof(Array), typeof(int) }),
                            value, Expression.Field(copy, field), Expression.ArrayLength(value)));
                    continue;
                }
                if (field.FieldType.IsArray)
                    value = Expression.Condition(Expression.Equal(value, Expression.Constant(null, field.FieldType)),
                        Expression.Constant(null, field.FieldType), Expression.Convert(Expression.Call(value, clone), field.FieldType));
                body.Add(Expression.Assign(Expression.Field(copy, field), value));
            }
            body.Add(copy);
            return Expression.Lambda<Func<laszip_point, laszip_point>>(Expression.Block(new[] { copy }, body), source).Compile();
        }

        private static void Check(laszip zip, int code, string what)
        {
            if (code != 0) throw new InvalidOperationException("Could not " + what + ": " + zip.get_error());
        }
    }
}
