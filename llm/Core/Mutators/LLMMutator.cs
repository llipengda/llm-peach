using System;
using Peach.Core;
using Peach.Core.Dom;


namespace Peach.LLM.Core.Mutators
{
    public abstract class LLMMutator : Mutator
    {
        private DataElement currentElement;

        public LLMMutator(DataElement obj) : base(obj) { }

        public override uint mutation { get; set; } = 1;

        public override int count => 1;

        /// <summary>
        /// Finds a rooted DSL path or a ./ or ../ path relative to the current obj.
        /// Array [] segments bind to obj's enclosing items when possible; otherwise
        /// a unique match is required. Concrete expanded paths are also supported.
        /// Missing nodes return null; invalid or ambiguous paths throw.
        /// This is structural access: absent Optional contents can be initialized,
        /// but unselected Choice branches and Array prototypes are not searched.
        /// </summary>
        public DataElement Find(DataElement obj, string path) => DslPath.Find(obj, path);

        /// <summary>
        /// Finds a rooted or explicit relative DSL path using the current mutation's
        /// element and array-item context. Available during PerformMutation and its hooks.
        /// The binding is restored when the mutation returns or throws.
        /// </summary>
        public DataElement Find(string path) => Find(
            currentElement ?? throw new InvalidOperationException(
                "Find(path) requires an active mutation. Use Find(obj, path) outside mutation hooks."), path);

        public int PickWeighted(int[] weights)
        {
            int sum = 0;
            foreach (int w in weights) sum += w;
            if (sum <= 0) return 0;
            int r = Next(sum);
            for (int i = 0; i < weights.Length; i++)
            {
                if (r < weights[i]) return i;
                r -= weights[i];
            }
            return weights.Length - 1;
        }

        public int Next(int max) 
        {
            return context.Random.Next(max);
        }

        public void NextBytes(byte[] buffer)
        {
            for (int i = 0; i < buffer.Length; i++)
            {
                buffer[i] = (byte)Next(256);
            }
        }

        public override void sequentialMutation(DataElement obj)
        {
            throw new NotImplementedException();
        }

        public override void randomMutation(DataElement obj)
        {
            var previous = currentElement;
            currentElement = obj;
            try
            {
                PerformMutation(obj);
            }
            finally
            {
                currentElement = previous;
            }
        }

        protected virtual void PerformMutation(DataElement obj)
        {
            throw new NotImplementedException("PerformMutation should be implemented by derived mutators.");
        }
    }
}
