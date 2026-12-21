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
    internal static class LasParallelReader
    {
        /// <summary>Total number of points, from the header.</summary>
        public static long PointCount(laszip reader)
        {
            var h = reader.header;
            return h.version_minor >= 4 && h.extended_number_of_point_records > 0
                ? (long)h.extended_number_of_point_records
                : h.number_of_point_records;
        }

        /// <summary>
        /// Splits the file into blocks of whole chunks and runs work on each block on a worker thread, with that thread's own reader
        /// positioned at the block's first point.  work must read exactly count points.  inOrder then gets each block's result on the
        /// calling thread, in file order.  At most a few blocks wait in memory at a time.
        /// </summary>
        public static void Read<T>(string path, Func<laszip, long, long, T> work, Action<T> inOrder, CancellationToken cancel, int threads = 0)
        {
            long count;
            var probe = new laszip();
            Check(probe, probe.open_reader(path, out bool compressed), "open " + path);
            try { count = PointCount(probe); }
            finally { probe.close_reader(); }
            if (count == 0) return;

            uint chunk = compressed ? ChunkSize(path) : 0;
            long blockSize = chunk == 0 || chunk == uint.MaxValue ? 50000 : chunk;
            ///Blocks of about 200,000 points keep seeking rare without making one thread wait long for the others
            blockSize *= Math.Max(1, 200000 / blockSize);
            long blockCount = (count + blockSize - 1) / blockSize;

            if (threads <= 0) threads = Math.Max(1, Math.Min(8, Environment.ProcessorCount - 1));
            threads = (int)Math.Min(threads, blockCount);

            var results = new T[blockCount];
            var ready = new bool[blockCount];
            var failures = new List<Exception>();
            long nextBlock = -1;
            var gate = new object();
            ///Workers may run ahead of the caller by this many blocks
            int window = threads * 3;
            long consumed = 0;

            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                var workers = Enumerable.Range(0, threads).Select(_ => Task.Factory.StartNew(() =>
                {
                    var reader = new laszip();
                    try
                    {
                        Check(reader, reader.open_reader(path, out bool _), "open " + path);
                        long position = 0;
                        while (true)
                        {
                            long block = Interlocked.Increment(ref nextBlock);
                            if (block >= blockCount) return;
                            lock (gate)
                            {
                                while (block >= consumed + window && !stop.IsCancellationRequested) Monitor.Wait(gate, 100);
                            }
                            stop.Token.ThrowIfCancellationRequested();

                            long start = block * blockSize;
                            long n = Math.Min(blockSize, count - start);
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
                    Task.WaitAll(workers.Select(t => t.ContinueWith(_ => { })).ToArray());
                }
                if (failures.Count > 0) throw failures[0];
                cancel.ThrowIfCancellationRequested();
            }
        }

        /// <summary>The chunk size from the LASzip VLR, which the library reads but does not show.  0 if it cannot be found.</summary>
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
