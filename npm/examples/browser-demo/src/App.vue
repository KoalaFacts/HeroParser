<script setup vapor lang="ts">
import { ref, onMounted } from "vue";
import { init } from "heroparser";
import heroParserPackage from "heroparser/package.json";
import CsvTab from "./components/CsvTab.vue";
import FixedWidthTab from "./components/FixedWidthTab.vue";
import ExcelTab from "./components/ExcelTab.vue";
import JsonlTab from "./components/JsonlTab.vue";
import HtbTab from "./components/HtbTab.vue";
import AiCopilotTab from "./components/AiCopilotTab.vue";

// Bootstrap state
const initialized = ref(false);
const initStatus = ref("Initializing HeroParser WASM Engine...");

// Tab selection
const activeTab = ref("csv");
const switchTab = (tab: string) => {
  activeTab.value = tab;
};

const heroParserVersion = heroParserPackage.version;
const faviconUrl = "./favicon.svg";
const iconsUrl = "./icons.svg";

onMounted(async () => {
  try {
    console.log("Bootstrapping WASM inside Vue Vapor SFC...");
    await init();
    console.log("WASM Initialized successfully!");
    initialized.value = true;
  } catch (err) {
    console.error("Initialization failed:", err);
    initStatus.value = "Failed to load WASM engine. Check dev console logs.";
  }
});
</script>

<template>
  <!-- Loading Overlay -->
  <div v-if="!initialized" id="init-overlay">
    <div class="spinner"></div>
    <div id="init-status">{{ initStatus }}</div>
  </div>

  <div class="container">
    <!-- Header link bar -->
    <div
      style="
        display: flex;
        justify-content: flex-end;
        gap: 1.5rem;
        margin-bottom: 1.5rem;
        font-size: 0.95rem;
      "
    >
      <a
        href="https://github.com/KoalaFacts/HeroParser"
        target="_blank"
        style="
          display: flex;
          align-items: center;
          gap: 0.4rem;
          color: var(--text-muted);
          text-decoration: none;
          transition: color 0.2s;
        "
        onmouseover="this.style.color = 'var(--text)'"
        onmouseout="this.style.color = 'var(--text-muted)'"
      >
        <svg style="width: 18px; height: 18px; fill: currentColor">
          <use :href="`${iconsUrl}#github-icon`"></use>
        </svg>
        GitHub
      </a>
      <a
        href="https://github.com/KoalaFacts/HeroParser#readme"
        target="_blank"
        style="
          display: flex;
          align-items: center;
          gap: 0.4rem;
          color: var(--text-muted);
          text-decoration: none;
          transition: color 0.2s;
        "
        onmouseover="this.style.color = 'var(--text)'"
        onmouseout="this.style.color = 'var(--text-muted)'"
      >
        <svg style="width: 18px; height: 18px; fill: none; stroke: currentColor">
          <use :href="`${iconsUrl}#documentation-icon`"></use>
        </svg>
        Documentation
      </a>
    </div>

    <!-- Header title -->
    <header>
      <div
        style="
          display: flex;
          align-items: center;
          justify-content: center;
          gap: 1rem;
          margin-bottom: 0.5rem;
        "
      >
        <img :src="faviconUrl" alt="HeroParser Logo" style="width: 48px; height: 48px" />
        <h1 style="margin: 0">HeroParser WASM</h1>
        <span class="ai-meta-size" title="HeroParser package version"
          >v{{ heroParserVersion }}</span
        >
      </div>
      <p class="tagline">
        HeroParser's low-allocation C# engine for CSV, Fixed-Width, Excel (.xlsx), JSONL, and HTB
        binary formats — with schema analysis, LLM repair, and format converters compiled to
        WebAssembly in your browser. Timings shown here are single in-browser runs, not benchmarks.
      </p>
    </header>

    <!-- Tabs Nav -->
    <div class="tabs-nav">
      <button
        id="nav-tab-csv"
        :class="['tab-btn', { active: activeTab === 'csv' }]"
        @click="switchTab('csv')"
      >
        CSV Parser
      </button>
      <button
        id="nav-tab-fixedwidth"
        :class="['tab-btn', { active: activeTab === 'fixedwidth' }]"
        @click="switchTab('fixedwidth')"
      >
        Fixed-Width
      </button>
      <button
        id="nav-tab-excel"
        :class="['tab-btn', { active: activeTab === 'excel' }]"
        @click="switchTab('excel')"
      >
        Excel (.xlsx)
      </button>
      <button
        id="nav-tab-jsonl"
        :class="['tab-btn', { active: activeTab === 'jsonl' }]"
        @click="switchTab('jsonl')"
      >
        JSONL
      </button>
      <button
        id="nav-tab-htb"
        :class="['tab-btn', { active: activeTab === 'htb' }]"
        @click="switchTab('htb')"
      >
        HTB Binary
      </button>
      <button
        id="nav-tab-ai"
        :class="['tab-btn', { active: activeTab === 'ai' }]"
        @click="switchTab('ai')"
      >
        AI Copilot (WebGPU)
      </button>
    </div>

    <CsvTab :active="activeTab === 'csv'" />
    <FixedWidthTab :active="activeTab === 'fixedwidth'" />
    <ExcelTab :active="activeTab === 'excel'" />
    <JsonlTab :active="activeTab === 'jsonl'" />
    <HtbTab :active="activeTab === 'htb'" />
    <AiCopilotTab :active="activeTab === 'ai'" />
  </div>
</template>
