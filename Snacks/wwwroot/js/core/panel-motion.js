// One moving selection per control, matching the player's settle and focus
// timings. Pointer hover tints a target without moving the selection.
const reduced = () => matchMedia('(prefers-reduced-motion: reduce)').matches;

export function followSelection(group) {
    if (!group) return () => {};
    const plate = document.createElement('span');
    plate.className = 'selection-plate';
    plate.setAttribute('aria-hidden', 'true');
    group.prepend(plate);
    let placed = false;
    let frame;
    function update(animate) {
        const selected = group.querySelector('[aria-current="page"], [aria-pressed="true"], [role=tab][aria-selected=true]');
        const control = group.querySelector(':focus-visible') ?? selected;
        const target = control?.closest('#mediaServerNav')?.querySelector('.server-menu-toggle') || control;
        if (!target?.offsetWidth) {
            plate.hidden = true;
            placed = false;
            return;
        }
        const box = group.getBoundingClientRect(), item = target.getBoundingClientRect();
        plate.style.transition = !animate || !placed || reduced() ? 'none' : '';
        plate.hidden = false;
        plate.classList.toggle('lit', target.matches(':focus-visible'));
        plate.style.width = item.width + 'px';
        plate.style.height = item.height + 'px';
        plate.style.transform = `translate3d(${item.left - box.left + group.scrollLeft}px,${item.top - box.top + group.scrollTop}px,0)`;
        placed = true;
    }
    function schedule() {
        cancelAnimationFrame(frame);
        frame = requestAnimationFrame(() => update(true));
    }
    const mutation = new MutationObserver(schedule);
    mutation.observe(group, { attributes: true, subtree: true, attributeFilter: ['aria-current','aria-pressed','aria-selected'], childList: true, characterData: true });
    const resize = new ResizeObserver(() => update(false));
    resize.observe(group);
    group.addEventListener('focusin', schedule);
    group.addEventListener('focusout', schedule);
    update(false);
    return () => {
        cancelAnimationFrame(frame);
        group.removeEventListener('focusin', schedule);
        group.removeEventListener('focusout', schedule);
        resize.disconnect();
        mutation.disconnect();
        plate.remove();
    };
}

let detachFilters;
export function animatePage(root, first = false) {
    detachFilters?.();
    detachFilters = followSelection(root?.querySelector('.list-filters'));
    if (!first && !reduced()) {
        root?.animate([{opacity: .3, transform: 'translateY(6px)'}, {opacity: 1, transform: 'none'}],
            {duration: 220, easing: 'cubic-bezier(.22,1,.36,1)'});
    }
}
