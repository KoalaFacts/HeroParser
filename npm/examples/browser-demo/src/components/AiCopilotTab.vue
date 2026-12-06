<script setup vapor lang="ts">
import { onMounted } from "vue";
import { useAiCopilot } from "../composables/useAiCopilot";

defineProps<{
  active: boolean;
}>();

const {
  aiModelLoaded,
  aiLoading,
  aiProgress,
  aiProgressLabel,
  aiInput,
  aiOutput,
  aiTime,
  aiTokensPerSec,
  showWarningModal,
  aiInferenceActive,
  triggerDownloadWarning,
  cancelDownload,
  startModelDownload,
  runAiAgent,
  clearAiCache,
  checkCacheOnMount,
} = useAiCopilot();

onMounted(() => {
  checkCacheOnMount();
});
</script>

<template>
  <div id="tab-ai" :class="['tab-content', { active }]">
    <div class="panel">
      <div class="panel-title">Local AI Configuration (WebGPU)</div>

      <div class="ai-card">
        <div class="ai-header-bar">
          <span style="font-weight: 600; font-size: 0.95rem">Gemma 4 (E2B) AI Model</span>
          <span class="ai-meta-size">~1.1 GB (Quantized)</span>
        </div>

        <div class="flex-column-gap">
          <div class="flex-between">
            <span
              class="status-badge"
              :class="aiModelLoaded ? 'ready' : aiLoading ? 'loading' : 'not-loaded'"
            >
              <span v-if="aiModelLoaded">🟢 Loaded & Ready</span>
              <span v-else-if="aiLoading">🟡 Downloading...</span>
              <span v-else>⚪ Not Loaded</span>
            </span>
            <button
              v-if="!aiModelLoaded"
              class="btn btn-secondary btn-small"
              @click="triggerDownloadWarning"
              :disabled="aiLoading"
            >
              Load AI Model
            </button>
            <button
              v-else
              class="btn btn-secondary btn-small btn-danger-outline"
              @click="clearAiCache"
            >
              Clear Cache
            </button>
          </div>

          <div v-if="aiLoading || aiModelLoaded" class="progress-container">
            <div class="progress-bar-fill" :style="{ width: aiProgress + '%' }"></div>
          </div>
          <div v-if="aiProgressLabel" class="ai-progress-text">
            {{ aiProgressLabel }}
          </div>
        </div>
      </div>

      <div class="form-group margin-top-small">
        <label for="ai-input">Unstructured Data Input</label>
        <textarea
          id="ai-input"
          v-model="aiInput"
          placeholder="Enter unstructured text..."
        ></textarea>
      </div>

      <button
        class="btn"
        @click="runAiAgent"
        :disabled="!aiModelLoaded || aiLoading || aiInferenceActive"
      >
        <span v-if="aiInferenceActive">Generating...</span>
        <span v-else-if="aiLoading">Loading...</span>
        <span v-else>Run AI Agent</span>
      </button>
    </div>

    <div class="panel">
      <div class="panel-title">Extracted JSON Schema Output</div>
      <div class="output-container">
        <pre id="ai-output" class="output-pre output-blue">{{ aiOutput }}</pre>
      </div>
      <div class="metrics-bar">
        <div>
          Inference Time: <span id="ai-metric-time" class="metric-value">{{ aiTime }}</span>
        </div>
        <div>
          Speed: <span id="ai-metric-speed" class="metric-value">{{ aiTokensPerSec }}</span>
        </div>
      </div>
    </div>
  </div>

  <!-- Custom Warning Modal Dialog -->
  <div v-if="showWarningModal" class="modal-overlay" @click.self="cancelDownload">
    <div class="modal-container">
      <div class="modal-header">
        <span class="modal-icon">⚠️</span>
        <span class="modal-title-text">Confirm Model Download</span>
      </div>
      <div class="modal-body">
        You are about to download the <strong>Gemma 4 (E2B) AI model (~1.1 GB)</strong> directly to
        your local browser storage. <br /><br />
        This model runs completely locally on your device via <strong>WebGPU</strong> (with
        automatic CPU fallback), ensuring 100% data privacy. However, the download requires a stable
        internet connection and may take a few minutes.
      </div>
      <div class="modal-actions">
        <button class="btn btn-secondary" @click="cancelDownload">Cancel</button>
        <button class="btn" @click="startModelDownload">Download Gemma 4</button>
      </div>
    </div>
  </div>
</template>
