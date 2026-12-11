using System;
using System.Collections.Generic;

namespace Timelapse.Storage
{
	/// <summary>
	/// A thread-safe least-recently-used cache bounded by total weight (e.g. bytes).
	/// </summary>
	public sealed class LruCache<TKey, TValue>
	{
		private sealed class Node
		{
			public TKey Key;
			public TValue Value;
			public long Weight;
		}

		private readonly object sync = new object();
		private readonly Dictionary<TKey, LinkedListNode<Node>> map;
		private readonly LinkedList<Node> order = new LinkedList<Node>();
		private readonly Func<TValue, long> weigh;
		private long capacity;
		private long totalWeight;
		private long hits, misses;

		/// <param name="capacity">Maximum total weight.  Items heavier than this are not cached.</param>
		/// <param name="weigh">Returns the weight of a value.</param>
		/// <param name="comparer">Key comparer.</param>
		public LruCache(long capacity, Func<TValue, long> weigh, IEqualityComparer<TKey> comparer = null)
		{
			this.capacity = Math.Max(0, capacity);
			this.weigh = weigh ?? (v => 1);
			map = new Dictionary<TKey, LinkedListNode<Node>>(comparer);
		}

		/// <summary>Maximum total weight.  Lowering it evicts items immediately.</summary>
		public long Capacity
		{
			get { lock (sync) return capacity; }
			set { lock (sync) { capacity = Math.Max(0, value); Trim(); } }
		}

		/// <summary>Current total weight.</summary>
		public long TotalWeight { get { lock (sync) return totalWeight; } }
		/// <summary>Number of cached items.</summary>
		public int Count { get { lock (sync) return map.Count; } }
		/// <summary>Number of successful lookups.</summary>
		public long Hits { get { lock (sync) return hits; } }
		/// <summary>Number of failed lookups.</summary>
		public long Misses { get { lock (sync) return misses; } }

		/// <summary>Gets a value and marks it most recently used.</summary>
		public bool TryGet(TKey key, out TValue value)
		{
			lock (sync)
			{
				if (map.TryGetValue(key, out LinkedListNode<Node> node))
				{
					order.Remove(node);
					order.AddFirst(node);
					value = node.Value.Value;
					hits++;
					return true;
				}
				misses++;
				value = default;
				return false;
			}
		}

		/// <summary>Returns true if the key is cached, without affecting recency or statistics.</summary>
		public bool Contains(TKey key)
		{
			lock (sync)
				return map.ContainsKey(key);
		}

		/// <summary>Adds or replaces a value.</summary>
		public void Set(TKey key, TValue value)
		{
			long w = Math.Max(0, weigh(value));
			lock (sync)
			{
				if (map.TryGetValue(key, out LinkedListNode<Node> existing))
				{
					totalWeight -= existing.Value.Weight;
					order.Remove(existing);
					map.Remove(key);
				}
				if (w > capacity)
					return;
				LinkedListNode<Node> node = order.AddFirst(new Node() { Key = key, Value = value, Weight = w });
				map[key] = node;
				totalWeight += w;
				Trim();
			}
		}

		/// <summary>Removes a key.</summary>
		public void Remove(TKey key)
		{
			lock (sync)
			{
				if (map.TryGetValue(key, out LinkedListNode<Node> node))
				{
					totalWeight -= node.Value.Weight;
					order.Remove(node);
					map.Remove(key);
				}
			}
		}

		/// <summary>Removes everything.</summary>
		public void Clear()
		{
			lock (sync)
			{
				map.Clear();
				order.Clear();
				totalWeight = 0;
			}
		}

		private void Trim()
		{
			while (totalWeight > capacity && order.Last != null)
			{
				LinkedListNode<Node> last = order.Last;
				order.RemoveLast();
				map.Remove(last.Value.Key);
				totalWeight -= last.Value.Weight;
			}
		}
	}
}
