document.querySelectorAll('[data-copy]').forEach(button => {
    button.addEventListener('click', async () => {
        const field = document.getElementById(button.dataset.copy);
        field.select();
        try {
            await navigator.clipboard.writeText(field.value);
            button.textContent = document.documentElement.lang.startsWith('zh') ? '已复制' : 'Copied';
        } catch {
            button.textContent = document.documentElement.lang.startsWith('zh') ? '请手动复制' : 'Copy manually';
        }
    });
});
