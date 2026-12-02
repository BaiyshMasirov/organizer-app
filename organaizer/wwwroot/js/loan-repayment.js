document.addEventListener('DOMContentLoaded', () => {
    const form = document.getElementById('loan-repayment-form');
    if (!form) return;

    const currency = form.elements['Input.PaymentCurrency'];
    const account = form.elements['Input.AccountId'];
    const principal = form.elements['Input.Principal'];
    const interest = form.elements['Input.Interest'];
    const rate = form.elements['Input.ExchangeRate'];
    const rateGroup = document.getElementById('repayment-rate');
    const rateUnit = document.getElementById('repayment-rate-unit');
    const principalOutput = document.getElementById('repayment-principal');
    const totalOutput = document.getElementById('repayment-total');
    const message = document.getElementById('repayment-preview-message');
    const loanCurrency = form.dataset.loanCurrency;
    const token = form.elements['__RequestVerificationToken'];
    let timer;
    let pendingRequest;

    function showMessage(text) {
        message.textContent = text;
        message.hidden = !text;
    }

    function updateCurrency() {
        for (const option of account.options) {
            if (!option.value) continue;
            option.disabled = option.dataset.currency !== currency.value;
            option.hidden = option.disabled;
        }
        if (account.selectedOptions[0]?.disabled) account.value = '';
        const needsRate = Boolean(currency.value && currency.value !== loanCurrency);
        rateGroup.hidden = !needsRate;
        rate.required = needsRate;
        rate.disabled = !needsRate;
        rateUnit.textContent = needsRate ? `${loanCurrency} за 1 ${currency.value}` : '';
    }

    function updatePreview() {
        clearTimeout(timer);
        pendingRequest?.abort();
        principalOutput.textContent = '—';
        totalOutput.textContent = '—';
        showMessage('');
        if (!currency.value || !(Number(principal.value) > 0) || (rate.required && !(Number(rate.value) > 0))) return;
        if (!principal.validity.valid || !interest.validity.valid || !rate.validity.valid) return;

        const values = new URLSearchParams({
            [token.name]: token.value,
            [currency.name]: currency.value,
            [principal.name]: principal.value,
            [interest.name]: interest.value || '0'
        });
        if (rate.required) values.set(rate.name, rate.value);

        timer = setTimeout(async () => {
            const request = new AbortController();
            pendingRequest = request;
            try {
                const response = await fetch(form.dataset.previewUrl, { method: 'POST', body: values, signal: request.signal });
                const result = await response.json();
                if (request.signal.aborted) return;
                if (!response.ok) {
                    showMessage(result.error || 'Не удалось рассчитать суммы.');
                    return;
                }
                principalOutput.textContent = result.principal;
                totalOutput.textContent = result.total;
                if (result.exceedsOutstanding) showMessage('Погашение превышает остаток основного долга.');
            } catch (error) {
                if (error.name !== 'AbortError') showMessage('Не удалось рассчитать суммы. Проверьте соединение.');
            }
        }, 250);
    }

    currency.addEventListener('change', () => {
        updateCurrency();
        updatePreview();
    });
    for (const field of [principal, interest, rate]) field.addEventListener('input', updatePreview);
    updateCurrency();
    updatePreview();
});
