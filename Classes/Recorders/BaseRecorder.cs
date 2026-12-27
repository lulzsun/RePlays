using System.Threading.Tasks;

namespace RePlays.Recorders {
    public abstract class BaseRecorder {
        public abstract void Start();
        public abstract Task<bool> StartRecording();
        public abstract Task<bool> StopRecording();
        public abstract void LostFocus();
        public abstract void GainedFocus();
        public abstract bool? TrySaveReplayBufferAndBookmarks();
        /// <summary>A frame of what is being recorded as NV12 pixels, for a recorder that can give one.</summary>
        public virtual Task<(byte[] pixels, int width, int height)?> GrabFrame() => Task.FromResult<(byte[], int, int)?>(null);
    }
}