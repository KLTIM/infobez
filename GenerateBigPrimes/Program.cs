using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

class Program
{
	// Параметры:
	const int BitLength = 16384; // требуемая длина в битах
	const int MillerRabinRounds = 64; // число раундов MR (повысить для меньшей вероятности ошибки)
	static readonly int ByteLength = BitLength / 8;

	// Небольшие простые для быстрой фильтрации
	static readonly int[] SmallPrimes = {
		3,5,7,11,13,17,19,23,29,31,37,41,43,47,53,59,61,67,71,73,79,83,89,97,
		101,103,107,109,113,127,131,137,139,149,151,157,163,167,173,179,181,191,193,197,199
	};

	static void Main(string[] args)
	{
		string outputFile = args.Length > 0 ? args[0] : "primes_16384.txt";
		int cpuCount = Environment.ProcessorCount;
		int workerCount = Math.Max(1, cpuCount / 2);

		Console.WriteLine($"Запуск генерации 16384-битных чисел. Используем {workerCount} рабочих потоков.");
		Console.WriteLine($"Файл вывода: {outputFile}");
		Console.WriteLine("Нажмите Ctrl+C для корректного завершения (программа завершит поток-писатель).");

		var cts = new CancellationTokenSource();
		Console.CancelKeyPress += (s, e) =>
		{
			Console.WriteLine("Получен Ctrl+C — останавливаемся...");
			e.Cancel = true;
			cts.Cancel();
		};

		var writeQueue = new BlockingCollection<string>(boundedCapacity: 1000);

		// Запускаем писатель в отдельной задаче
		var writerTask = Task.Run(() =>
		{
			using var sw = new System.IO.StreamWriter(outputFile, append: true, encoding: Encoding.ASCII);
			sw.AutoFlush = true;
			try
			{
				foreach (var line in writeQueue.GetConsumingEnumerable(cts.Token))
				{
					sw.WriteLine(line);
				}
			}
			catch (OperationCanceledException) { /* нормальное завершение */ }
		}, cts.Token);

		// Запускаем рабочие задачи
		var workers = new Task[workerCount];
		for (int i = 0; i < workerCount; i++)
		{
			int workerId = i;
			workers[i] = Task.Run(() =>
			{
				var rng = RandomNumberGenerator.Create();
				while (!cts.Token.IsCancellationRequested)
				{
					// Генерируем случайное 16384-битное нечётное число с установленным старшим битом
					BigInteger candidate = GenerateRandomOddBigInteger(rng, ByteLength);

					// Быстрая проверка на делимость малыми простыми:
					if (!PassesSmallPrimes(candidate)) continue;

					// Миллер-Рабин
					if (IsProbablePrime(candidate, MillerRabinRounds, rng))
					{
						// Форматируем в hex (или в base64) — hex даёт полный контроль
						string hex = BigIntegerToHex(candidate);
						// Помещаем в очередь на запись (по одной строке)
						writeQueue.Add(hex, cts.Token);
						Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] Worker {workerId} нашёл вероятное простое (hex, {hex.Length} hex chars).");
					}
				}
			}, cts.Token);
		}

		// Ждём завершения рабочих задач (при Ctrl+C они отменятся)
		try
		{
			Task.WaitAll(workers);
		}
		catch (AggregateException) { /* ожидаемо при отмене */ }
		finally
		{
			// Закрываем очередь и ждём писателя
			writeQueue.CompleteAdding();
			try { writerTask.Wait(); } catch { }
			Console.WriteLine("Готово.");
		}
	}

	static BigInteger GenerateRandomOddBigInteger(RandomNumberGenerator rng, int byteLength)
	{
		// Little-endian byte array для BigInteger
		byte[] bytes = new byte[byteLength];
		rng.GetBytes(bytes);

		// Сделаем число требуемой длины бит: установим старший бит (в старшем байте)
		// Для little-endian старший байт находится в bytes[byteLength - 1]
		bytes[byteLength - 1] |= 0x80; // устанавливаем верхний бит, чтобы длина была ровно BitLength

		// Сделаем число нечётным
		bytes[0] |= 1;

		// Добавим ещё один байт 0 в конце, чтобы гарантировать положительность (BigInteger использует знаковый байт)
		byte[] extended = new byte[byteLength + 1];
		Array.Copy(bytes, extended, byteLength);
		extended[byteLength] = 0x00;

		return new BigInteger(extended);
	}

	static bool PassesSmallPrimes(BigInteger n)
	{
		foreach (int p in SmallPrimes)
		{
			if (n % p == 0)
				return false;
		}
		return true;
	}

	static bool IsProbablePrime(BigInteger n, int rounds, RandomNumberGenerator rng)
	{
		if (n < 2) return false;
		if (n % 2 == 0) return n == 2;

		// write n-1 as d * 2^s
		BigInteger d = n - 1;
		int s = 0;
		while ((d & 1) == 0)
		{
			d >>= 1;
			s++;
		}

		byte[] buffer = new byte[n.GetByteCount()];

		for (int i = 0; i < rounds; i++)
		{
			BigInteger a = RandomBigIntegerInRange(rng, 2, n - 2, buffer);
			BigInteger x = BigInteger.ModPow(a, d, n);
			if (x == 1 || x == n - 1) continue;

			bool nextRound = false;
			for (int r = 1; r < s; r++)
			{
				x = BigInteger.ModPow(x, 2, n);
				if (x == n - 1) { nextRound = true; break; }
				if (x == 1) return false;
			}
			if (nextRound) continue;
			return false;
		}
		return true; // вероятно простое
	}

	static BigInteger RandomBigIntegerInRange(RandomNumberGenerator rng, BigInteger minInclusive, BigInteger maxInclusive, byte[] buffer)
	{
		if (minInclusive > maxInclusive) throw new ArgumentException("min > max");
		BigInteger range = maxInclusive - minInclusive + 1;
		int bytesNeeded = range.GetByteCount();
		byte[] tmp = buffer.Length >= bytesNeeded ? buffer : new byte[bytesNeeded];

		while (true)
		{
			rng.GetBytes(tmp, 0, bytesNeeded);
			// ensure most significant bits that exceed range are zeroed:
			// convert to BigInteger
			byte[] extended = new byte[bytesNeeded + 1];
			Array.Copy(tmp, extended, bytesNeeded);
			extended[bytesNeeded] = 0;
			BigInteger candidate = new BigInteger(extended);

			if (candidate < range)
				return minInclusive + candidate;
			// иначе повторяем
		}
	}

	static string BigIntegerToHex(BigInteger value)
	{
		if (value.Sign < 0) value = -value;
		byte[] bytes = value.ToByteArray(); // little-endian two's complement
											// Remove trailing zero byte if present (it might be sign byte)
		if (bytes.Length > 1 && bytes[^1] == 0) Array.Resize(ref bytes, bytes.Length - 1);
		// Convert to big-endian hex
		Array.Reverse(bytes);
		var sb = new StringBuilder(bytes.Length * 2);
		foreach (var b in bytes)
			sb.AppendFormat("{0:x2}", b);
		return sb.ToString();
	}
}